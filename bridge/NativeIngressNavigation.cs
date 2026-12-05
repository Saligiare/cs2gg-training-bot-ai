using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Utils;
using Vector3 = System.Numerics.Vector3;

namespace CS2GGTrainingAim;

// Training owns the approach until area entry or native sight of the player.
// After handoff native combat movement passes through, while map-wide Hunt
// remains disabled for registered training bots.
internal sealed class NativeIngressNavigation : IDisposable
{
    private const int Fastest = 1;
    private const string MoveToSignature =
        "F2 0F 10 02 F2 0F 11 81 E8 02 00 00 8B 42 08 48 8D 91 E0 02 00 00 89 81 F0 02 00 00 44 89 81 F4 02 00 00 E9 ? ? ? ?";
    private const string HuntUpdateSignature =
        "48 89 4C 24 08 55 57 48 81 EC E8 00 00 00 48 8B 05 ? ? ? ? 48 8B FA 48 8B E9 F3 0F 10 40 30 F3 0F 5C 82 C8 05 00 00";
    private const string WalkSignature =
        "48 89 5C 24 18 57 48 83 EC 20 48 8B F9 48 8D 54 24 38 48 81 C1 D0 4F 00 00 E8 ? ? ? ? 4C 8D 87 DC 4F 00 00 48 8B C8 48 8D 54 24 30 E8 ? ? ? ? 80 38 00 7C ? C6 87 C0 00 00 00 00";
    // AttackState::OnUpdate can both request a retreat and enter Hide directly.
    private const string RetreatToSafetySignature =
        "48 89 5C 24 18 55 48 83 EC 60 0F 29 7C 24 40 48 8B D9 0F 28 FA E8 ? ? ? ? 48 8B E8 48 85 C0";
    private const string HideAtPositionSignature =
        "48 8B C4 48 89 58 08 48 89 68 10 48 89 70 18 48 89 78 20 41 56 48 81 EC A0 00 00 00 F3 0F 10 1D ? ? ? ? 48 8B D9 0F 29 70 E8";
    // Same verified Windows CCSBot::ComputePath ABI used by Smarter's task
    // driver; native producers can reach this without going through MoveTo.
    private const string ComputePathSignature =
        "48 8B C4 48 89 58 18 48 89 70 20 55 57 41 54 41 55 41 56 48 8D A8 F8 FE FF FF 48 81 EC E0 01 00 00 44 0F 29 40 A8 45 8B E0";
    // CCSBot::UpdatePathMovement returns 2 on a failed path. A replacement
    // may reach this follower before it requests any new path.
    private const string UpdatePathMovementSignature =
        "48 8B C4 48 89 58 18 88 50 10 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 90 48 81 EC 70 01 00 00";
    private sealed record AssignedGoal(Vector3 Position,nint Pawn,int SpawnCount) {
        public bool MatchesLife(nint pawn) => pawn==Pawn&&new CCSPlayerPawn(pawn).NumSpawns==SpawnCount;
    }
    private readonly MemoryFunctionVoid<nint,nint,int> _moveTo;
    private readonly MemoryFunctionVoid<nint> _idle;
    private readonly NativeMoveTo _state;
    private readonly NativePathLayout _path;
    private readonly Dictionary<nint,AssignedGoal> _goals=[];
    private readonly Func<nint,nint> _ownedPawn;
    private readonly Func<nint,nint> _huntPawn;
    private readonly Func<nint,nint>? _meleeRushPawn;
    private readonly Action<nint,nint,bool> _preserveEnemy;
    private readonly (BaseMemoryFunction Function, Func<DynamicHook,HookResult> Callback)[] _hooks;
    private readonly Vector _goal = new(0,0,0);
    private int _installed;
    public int IssuedGoals { get; private set; }
    public int CompletedGoals { get; private set; }
    public int RejectedMoves { get; private set; }
    public int SuppressedHunts { get; private set; }

    public NativeIngressNavigation(Func<nint,nint> ownedPawn, Func<nint,nint>? meleeRushPawn = null,
        Func<nint,nint>? huntPawn = null)
    {
        if(!OperatingSystem.IsWindows())throw new PlatformNotSupportedException("The training AI bundle targets Windows.");
        _ownedPawn=ownedPawn;
        _huntPawn=huntPawn??ownedPawn;
        _meleeRushPawn=meleeRushPawn;
        _preserveEnemy=NativeAttackPerception.Bind();
        _state=NativeMoveTo.Resolve(NativeAPI.FindSignature(Addresses.ServerPath,MoveToSignature),
            NativeAPI.FindSignature(Addresses.ServerPath,NativeMoveTo.IdleSignature));
        _path=NativePathLayout.Resolve(Schema.GetSchemaOffset("CCSBot","m_pathIndex"),
            NativeAPI.FindSignature(Addresses.ServerPath,NativePathLayout.ResetSignature),
            NativeAPI.FindSignature(Addresses.ServerPath,NativePathLayout.FollowSignature),
            NativeAPI.FindSignature(Addresses.ServerPath,NativePathLayout.ReadSegmentSignature));
        _moveTo=new(MoveToSignature);
        _idle=new(NativeMoveTo.IdleSignature);
        if(_idle.Handle==0)throw new InvalidOperationException("CCSBot::Idle binding unavailable.");
        _hooks=[(new MemoryFunctionVoid<nint,nint>(HuntUpdateSignature),OnHuntUpdate),
            (_moveTo,OnNativeMoveTo),(new MemoryFunctionVoid<nint>(WalkSignature),OnWalk),
            (new MemoryFunctionVoid<nint,nint>(NativeAttackPerception.AttackSignature),OnAttack),
            (new MemoryFunctionWithReturn<nint,nint,int,float,nint,byte>(ComputePathSignature),OnComputePath),
            (new MemoryFunctionWithReturn<nint,byte,float,float,int>(UpdatePathMovementSignature),OnUpdatePathMovement),
            (new MemoryFunctionWithReturn<nint,float,float,byte>(RetreatToSafetySignature),OnRetreatToSafety),
            (new MemoryFunctionVoid<nint,nint,float,byte>(HideAtPositionSignature),OnHideAtPosition)];
    }

    public void InstallHooks()
    {
        if(_installed==_hooks.Length)return;
        try {
            foreach(var (function,callback) in _hooks) {
                if(function.Handle==0)throw new InvalidOperationException($"Native ingress hook unavailable: {callback.Method.Name}");
                function.Hook(callback,HookMode.Pre);_installed++;
            }
        } catch {Unhook();throw;}
    }

    private HookResult OnHuntUpdate(DynamicHook hook)
    {
        if(_huntPawn(hook.GetParam<nint>(1))==0)return HookResult.Continue;
        SuppressedHunts++;return HookResult.Handled;
    }
    private HookResult OnNativeMoveTo(DynamicHook hook)
    {
        if(_ownedPawn(hook.GetParam<nint>(0))==0)return HookResult.Continue;
        RejectedMoves++;return HookResult.Handled;
    }
    private HookResult OnComputePath(DynamicHook hook)
    {
        nint bot=hook.GetParam<nint>(0);
        nint pawn=_ownedPawn(bot);
        if(pawn==0)return HookResult.Continue;
        nint address=hook.GetParam<nint>(1);
        if(address!=0&&_goals.TryGetValue(bot,out var assigned)&&assigned.MatchesLife(pawn))
        {
            var requested=new Vector(address);
            var goal=assigned.Position;
            if(MathF.Abs(requested.X-goal.X)<=.5f&&MathF.Abs(requested.Y-goal.Y)<=.5f&&MathF.Abs(requested.Z-goal.Z)<=.5f)
                return HookResult.Continue;
        }
        hook.SetReturn((byte)0);
        return HookResult.Handled;
    }
    private HookResult OnUpdatePathMovement(DynamicHook hook)
    {
        nint bot=hook.GetParam<nint>(0);
        nint pawn=_ownedPawn(bot);
        if(pawn==0)return HookResult.Continue;
        if(_goals.TryGetValue(bot,out var assigned)&&assigned.MatchesLife(pawn)&&
            _state.IsActiveGoal(bot,assigned.Position.X,assigned.Position.Y,assigned.Position.Z,Fastest))
            return HookResult.Continue;
        hook.SetReturn(2);
        return HookResult.Handled;
    }
    private HookResult OnAttack(DynamicHook hook)
    {
        nint bot=hook.GetParam<nint>(0);
        if(_ownedPawn(bot)==0)return HookResult.Continue;
        var enemy=hook.GetParam<nint>(1);
        _preserveEnemy(bot,enemy,false);
        return HookResult.Handled;
    }
    private HookResult OnWalk(DynamicHook hook)
    {
        var address=hook.GetParam<nint>(0);var pawnAddress=_ownedPawn(address);
        bool ownsIngress=pawnAddress!=0;
        if(!ownsIngress)pawnAddress=_meleeRushPawn?.Invoke(address)??0;
        if(pawnAddress==0)return HookResult.Continue;
        var bot=new CCSBot(address);
        if(!ownsIngress&&NativeAttackPerception.VisibleTarget(bot)==0)return HookResult.Continue;
        var pawn=new CCSPlayerPawn(pawnAddress);
        if(!pawn.IsValid||(pawn.Flags&1)==0||pawn.MoveType!=MoveType_t.MOVETYPE_WALK||bot.IsCrouching)
            return HookResult.Continue;
        bot.IsRunning=true;return HookResult.Handled;
    }
    private HookResult OnRetreatToSafety(DynamicHook hook)
    {
        if(!BlocksCover(hook.GetParam<nint>(0)))return HookResult.Continue;
        // A false result keeps the caller in native AttackState.
        hook.SetReturn((byte)0);
        return HookResult.Handled;
    }
    private HookResult OnHideAtPosition(DynamicHook hook) =>
        BlocksCover(hook.GetParam<nint>(0))?HookResult.Handled:HookResult.Continue;
    private bool BlocksCover(nint bot) => _ownedPawn(bot)!=0||(_meleeRushPawn?.Invoke(bot)??0)!=0;
    public bool OwnsGoal(CCSBot bot,Vector3 goal)=>
        _goals.TryGetValue(bot.Handle,out var assigned)&&assigned.Position==goal&&
        _state.IsActiveGoal(bot.Handle,goal.X,goal.Y,goal.Z,Fastest);
    public (int Index,Vector3? Position) ActiveWaypoint(CCSBot bot,Vector3 goal)=>
        OwnsGoal(bot,goal)?_path.ActiveWaypoint(bot.Handle):(-1,null);
    public (int Index,Vector3? Endpoint) InspectPath(CCSBot bot) => _path.ActivePath(bot.Handle);
    public bool HasActiveLadder(CCSBot bot,Vector3 goal) =>
        _path.HasActiveLadder(bot.Handle)&&OwnsGoal(bot,goal);
    public bool FollowsLastContact(CCSBot bot,nint enemy,Vector3 lastPosition) =>
        bot.IsAttacking&&(bot.Enemy.Value is not { } current||current.Handle==enemy)&&
        _path.ActivePath(bot.Handle) is { Index: >=0, Endpoint: { } endpoint }&&
        SearchReturn.Near(endpoint,lastPosition,24,24);
    public bool EndsInArea(CCSBot bot,TrainingMovementArea area) =>
        _path.ActivePath(bot.Handle) is { Index: >=0, Endpoint: { } endpoint }&&area.Contains(endpoint);
    public (float Distance,bool EntersArea)? ActiveDistanceToArea(CCSBot bot,Vector3 goal,Vector3 position,TrainingMovementArea area)
    {
        if(!OwnsGoal(bot,goal)||_path.ReadRemainingPoints(bot.Handle) is not { Count: > 0 } points)return null;
        float distance=0;
        foreach(var point in points)
        {
            float length=Vector3.Distance(position,point);
            if(area.FirstEntryFraction(position,point) is { } entry)return (distance+length*entry,true);
            distance+=length;
            position=point;
        }
        // A partial native path can already be longer than the entire
        // verified route. Its observed length is a lower bound.
        return (distance,false);
    }
    public bool MoveTo(CCSBot bot,Vector3 goal,bool forceFirstBind=false)
    {
        // A new placement lifetime must explicitly bind even when the old
        // lifetime happened to retain the same saved-spawn coordinates.
        if(!forceFirstBind&&OwnsGoal(bot,goal))return false;
        nint pawn=_ownedPawn(bot.Handle);
        if(pawn==0)return false;
        SendGoal(bot,goal,pawn);IssuedGoals++;return true;
    }
    public void CompleteIngress(CCSBot bot,Vector3 goal,nint observedEnemy=0,bool retry=false)
    {
        try {
            if(!OwnsGoal(bot,goal))return;
            RetireMovement(bot,observedEnemy);
            if(!retry)CompletedGoals++;
        }
        finally {_goals.Remove(bot.Handle);}
    }
    public void RetireUnassignedMovement(CCSBot bot,nint observedEnemy)
    {
        // The bridge may be taking over from combat or handing off before
        // its first MoveTo. Retire an old route even without an assignment.
        var (index,_)=_path.ActiveWaypoint(bot.Handle);
        bool inheritedEnemy=observedEnemy==0&&bot.Enemy.Value is {IsValid:true};
        if(!bot.IsAttacking&&!inheritedEnemy&&!_path.HasActiveLadder(bot.Handle)&&index<0)return;
        RetireMovement(bot,observedEnemy);
    }
    private void RetireMovement(CCSBot bot,nint observedEnemy)
    {
        // Native Idle clears the route. Restore only sight already
        // validated against the current placement.
        _idle.Invoke(bot.Handle);
        if(observedEnemy!=0)_preserveEnemy(bot.Handle,observedEnemy,true);
        ResetRepath(bot);
    }
    private void SendGoal(CCSBot bot,Vector3 goal,nint pawn)
    {
        // Verified native CountdownTimer constructor values. A future timestamp
        // makes ComputePath retain the old path despite MoveTo's new XYZ.
        // Keep WorldGroupId intact and let the native path builder replace it.
        ResetRepath(bot);
        _goals[bot.Handle]=new(goal,pawn,new CCSPlayerPawn(pawn).NumSpawns);
        _goal.X=goal.X;_goal.Y=goal.Y;_goal.Z=goal.Z;
        try {_moveTo.Invoke(bot.Handle,_goal.Handle,Fastest,bypasshook:true);}
        catch {_goals.Remove(bot.Handle);throw;}
    }
    private static void ResetRepath(CCSBot bot)
    {
        var timer=bot.RepathTimer;
        timer.Duration=0;timer.Timestamp=-1;timer.Timescale=1;
    }
    public void Forget(nint bot)=>_goals.Remove(bot);
    public void ResetEvidence(){IssuedGoals=CompletedGoals=RejectedMoves=SuppressedHunts=0;_goals.Clear();}
    private void Unhook() {
        while(_installed>0) {
            var (function,callback)=_hooks[--_installed];
            function.Unhook(callback,HookMode.Pre);
        }
    }
    public void Dispose(){try{Unhook();}finally{_goals.Clear();}}
}
