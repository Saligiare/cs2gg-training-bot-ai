using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Utils;
using CS2GGTrainingAim;
using Microsoft.Extensions.Logging;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

public partial class BotState
{
    private Func<int,string?>? _searchScope;
    private Func<int,nint>? _directPursuitTarget;
    private const float LocalPursuitDistance=224;
    private const float KnifeCorridorArrivalHeight=16;
    private const float CombatSightGrace=.25f;
    private readonly Dictionary<int,ParkourPawn> _parkourPawns=[];
    private SmarterJumpRoutes? _parkourRoutes;
    private int _deckProbeTick=int.MinValue;
    private int _pursuitPlanTick=int.MinValue;
    private int _shortcutPlanTick=int.MinValue;
    private SmarterNativeTaskDriver? _parkourNative;
    private string? _parkourMap;
    private bool _parkourFailed;
    private string? _failedArenaSession;
    private static string ArenaSession(string scopeKey)
    {
        int generation=scopeKey.LastIndexOf(':');
        return generation<0?scopeKey:scopeKey[..generation];
    }
    private enum ArenaPhase { Pursuit, Approach, Traverse, Combat, Blocked, Suspended, Planning }
    private enum PursuitEnd { Player, PlatformBase, KnifeContact }
    private sealed class ParkourPawn(nint pawn,TrainingSearchScope scope,string encoded,IJumpPulseChannel? jumpPulse=null,
        Func<float>? maximumGroundSpeed=null)
    {
        public nint Pawn { get; }=pawn;
        public TrainingSearchScope Scope { get; }=scope;
        public string Encoded { get; }=encoded;
        public nint Bot;
        public SmarterJumpState State { get; }=new(jumpPulse,maximumGroundSpeed);
        public Vector3? Goal;
        public float NextPursuitGoalAt;
        public Vector3? PursuitGround;
        public Vector3? LivePursuitTarget;
        public Vector3? PlannedPursuitTarget;
        public NavigationIngressGoal? PursuitRoute;
        public PursuitEnd PursuitDestination;
        public int PursuitCheckpoint;
        public float NextPursuitPlanAt;
        public (Vector3 Start, Vector3 Target, bool HasJump, float Until)? Shortcut;
        public ArenaPhase Phase;
        public bool AllowCombat;
        public (ArenaPhase Phase, string Feedback, Vector3? Goal, string? Reason)? LastEvidence;
        public nint LockedHuman;
        public (Vector3 Position, float At)? LastCombatSight;
        public (Vector3 Target, float Distance, float Since)? MeleeProgress;
        public (Vector3 Position, Vector3 Target, float Until, bool Blocked)? MeleeLane;
        public bool MeleeRush;
        public (nint Enemy, Vector3 From, Vector3 To, float EyeHeight, float Until, bool Hit)? KnifeContact;
        public float NextKnifeHopAt;
        public (nint Enemy, Vector3 From, Vector3 To, float Until, bool Blocked)? RifleShot;
    }

    private void ResolveParkourScope()
    {
        ResolveTrainingCombatSettings();
        try { _searchScope=new PluginCapability<Func<int,string?>>("cs2gg:search-scope").Get(); }
        catch { _searchScope=null; }
        try { _directPursuitTarget=new PluginCapability<Func<int,nint>>("cs2gg:direct-pursuit-target").Get(); }
        catch { _directPursuitTarget=null; }
    }

    private bool EnsureArenaTaskRuntime()
    {
        if(_botController is not IBotControllerApi api||api.ApiVersion!=1)
            throw new InvalidOperationException("Smarter arena tasks require BotController API version 1.");
        if (api is not IJumpPulseChannel) NativeJumpPulseChannel.CheckExports();
        foreach(string name in new[]{"sv_gravity","sv_jump_impulse","sv_airaccelerate"})
        {
            var variable=CounterStrikeSharp.API.Modules.Cvars.ConVar.Find(name);
            float value=variable?.GetPrimitiveValue<float>()??float.NaN;
            if(!float.IsFinite(value)||value<0||name!="sv_airaccelerate"&&value==0)
                throw new InvalidOperationException($"Arena physics variable unavailable: {name}");
        }
        if(PlatformJumpCatalog.ForMap(Server.MapName).Navigation is null)
            throw new InvalidOperationException($"No arena navigation dataset for {Server.MapName}.");
        _parkourNative??=new(OwnsArenaNativeMovement,BlocksArenaAttack,SameFloorMeleeTarget,TraceGroundedMeleeGoal,IsArenaTrackingTarget);
        return true;
    }

    private bool HasParkourInput(int slot)=>_parkourPawns.TryGetValue(slot,out var actor)&&actor.State.OwnsInput;
    private bool HasParkourApproach(int slot)=>_parkourPawns.TryGetValue(slot,out var actor)&&actor.Phase!=ArenaPhase.Combat;
    private bool HasArenaMovement(int slot)=>HasParkourApproach(slot);

    private ParkourPawn? ArenaOwner(nint bot)
    {
        if(bot==0||_parkourPawns.Count==0||new CCSBot(bot).Controller is not
            {IsValid:true,HasBeenControlledByPlayerThisRound:false} player)return null;
        int slot=player.Slot;
        return _parkourPawns.TryGetValue(slot,out var actor)&&actor.Bot==bot&&
            actor.Scope.Map==Server.MapName&&_searchScope?.Invoke(slot)==actor.Encoded ? actor : null;
    }

    private bool OwnsArenaNativeMovement(nint bot)
    {
        var actor=ArenaOwner(bot);
        return actor is not null&&!actor.AllowCombat&&(actor.Goal.HasValue||actor.State.OwnsInput||actor.Phase==ArenaPhase.Blocked);
    }
    private bool IsArenaTrackingTarget(nint bot,nint target) =>
        ArenaOwner(bot) is not { } actor||target!=0&&target==actor.LockedHuman;

    private bool BlocksArenaAttack(nint bot,nint target)
    {
        var actor=ArenaOwner(bot);
        return actor is not null&&!actor.AllowCombat&&(actor.Goal.HasValue||actor.State.OwnsInput||actor.Phase==ArenaPhase.Blocked)&&
            !(actor.State.Input.AllowsAirCombat&&NativeAttackPerception.CanResume(new CCSBot(bot),target));
    }

    private (Vector3 AirborneOrigin,float GroundZ)? SameFloorMeleeTarget(nint address)
    {
        if(ArenaOwner(address) is not { Phase:ArenaPhase.Combat, AllowCombat:true } actor||actor.State.OwnsInput)
            return null;
        var bot=new CCSBot(address);
        var pawn=new CCSPlayerPawn(actor.Pawn);
        if(!bot.IsAttacking||!bot.IsEnemyVisible||!HasActiveArenaKnife(pawn)||
            pawn.MoveType!=MoveType_t.MOVETYPE_WALK||(pawn.Flags&1)==0||pawn.AbsOrigin is not { } from||
            bot.Enemy.Value is not { IsValid:true, LifeState:0, MoveType:MoveType_t.MOVETYPE_WALK, AbsOrigin:{ } at } enemy||
            (enemy.Flags&1)!=0||!actor.State.RecentlySaw(enemy.Handle,Server.CurrentTime)||
            actor.State.LastSeenTarget is not { } floor||MathF.Abs(floor.Z-from.Z)>ParkourNavigation.NativeStepHeight)
            return null;
        var air=new Vector3(at.X,at.Y,at.Z);
        if(air.Z<=floor.Z||!SearchReturn.Near(air,floor,64,64))return null;
        var groundedTarget=new Vector3(air.X,air.Y,floor.Z);
        // An open standing hull lane confirms the same deck. A box, gap
        // or a target on a different deck remains native/parkour territory.
        return PlatformGround.HasGroundLane(pawn,new(from.X,from.Y,from.Z),groundedTarget) ? (air,floor.Z) : null;
    }

    private bool NeedsMeleeDeckRoute(ParkourPawn actor,CCSPlayerPawn pawn,Vector3 position,Vector3 target,bool visible,float now)
    {
        if(!SearchReturn.Near(position,target,224,160))
        { actor.MeleeProgress=null;return false; }
        if (target.Z >= position.Z - ParkourNavigation.NativeStepHeight)
        {
            if (!visible || actor.Phase != ArenaPhase.Combat) { actor.MeleeProgress = null; return false; }
            float distance = Vector3.Distance(position, target);
            if (actor.MeleeProgress is not { } progress || !SearchReturn.Near(target, progress.Target, 16, 8) ||
                distance < progress.Distance - 8)
                actor.MeleeProgress = progress = (target, distance, now);
            // Native Attack can hold at the lip of a small step even while
            // the player retreats out of reach. Let a real movement plan
            // take over once the bot stops getting closer.
            return now - progress.Since >= .75f;
        }
        // A lower deck may need a drop or stair route immediately.
        if(actor.MeleeLane is { } cached&&now<cached.Until&&SearchReturn.Near(position,cached.Position,16,8)&&
            SearchReturn.Near(target,cached.Target,16,8))return cached.Blocked;
        if(_deckProbeTick==Server.TickCount)return false;
        _deckProbeTick=Server.TickCount;
        bool blocked=!PlatformGround.HasGroundLane(pawn,position,target);
        actor.MeleeLane=(position,target,now+.5f,blocked);
        return blocked;
    }

    // Called once before the normal combat writers. One per-pawn task
    // follows the human through ground pursuit, traversal and native combat.
    // Return true only while input traversal owns the whole current frame.
    private bool UpdateParkour(CCSPlayerController player,CCSPlayerPawn pawn,CCSBot bot,float now)
    {
        int slot=player.Slot;
        string? encoded=(_trainingMovementOwner?.Invoke(slot)??0)==0 ? _searchScope?.Invoke(slot) : null;
        if(encoded is null||pawn.LifeState!=0||_botController is not IBotControllerApi api)
        { CancelParkour(slot);return false; }
        bool mapChanged=_parkourMap!=Server.MapName;
        if(mapChanged)
        { ResetParkour();_parkourMap=Server.MapName; }
        if(_parkourFailed)
        {
            var replacement=TrainingSearchScope.Decode(encoded);
            if(replacement is null||_failedArenaSession is null||ArenaSession(replacement.Key)==_failedArenaSession)return true;
            // A readiness probe alone cannot restart the failed old session.
            // Only Training publishing a newly committed session/epoch does.
            _parkourFailed=false;_failedArenaSession=null;
        }
        if(mapChanged||_parkourNative is null)EnsureArenaTaskRuntime();
        _parkourRoutes??=new(PlatformJumpCatalog.ForMap(Server.MapName));
        if(_parkourPawns.TryGetValue(slot,out var old)&&(old.Pawn!=pawn.Handle||old.Encoded!=encoded))CancelParkour(slot);
        if(!_parkourPawns.TryGetValue(slot,out var actor))
        {
            var scope=TrainingSearchScope.Decode(encoded);
            if(scope is null||scope.Map!=Server.MapName||scope.Pawn!=pawn.Handle)
                throw new InvalidOperationException("Training published an invalid arena search scope.");
            actor=new(pawn.Handle,scope,encoded,api as IJumpPulseChannel ?? new NativeJumpPulseChannel(pawn.Handle),
                () => SmarterJumpRoutes.MaximumGroundSpeed(pawn));
            _parkourPawns.Add(slot,actor);
        }
        actor.Bot=bot.Handle;
        actor.MeleeRush=false;
        if(_directPursuitTarget is null)
            throw new InvalidOperationException("Training's live pursuit target capability is unavailable.");
        nint pursuitTarget=_directPursuitTarget(slot);
        if(actor.LockedHuman!=pursuitTarget)
        {
            actor.LockedHuman=pursuitTarget;
            actor.LastCombatSight=null;
            actor.PursuitGround=null;
        }
        if(pawn.AbsOrigin is not { } origin)return false;
        var position=new Vector3(origin.X,origin.Y,origin.Z);
        if(api.IsLocked(slot,LockKind.All)&&(!actor.State.OwnsInput||actor.State.Input.AllowsAirCombat))
        {
            actor.State.Suspend(api,slot);
            actor.Goal=null;actor.AllowCombat=true;actor.Phase=ArenaPhase.Suspended;
            _parkourNative!.Discard(bot.Handle);
            ObserveArenaEvidence(slot,actor,NativeTaskFeedback.None,position,(pawn.Flags&1)!=0);
            return true;
        }
        if(pawn.MoveType==MoveType_t.MOVETYPE_LADDER || (actor.State.Approaching||actor.Phase==ArenaPhase.Pursuit)&&actor.Goal is { } ladderGoal&&
            _parkourNative!.HasActiveLadder(bot,ladderGoal))
        {
            // Native MoveTo also owns the jump to attach to its ladder.
            actor.State.YieldLadder(api,slot);
            return true;
        }
        var enemy=bot.Enemy.Value;
        var tracked=pursuitTarget!=0 ? new CCSPlayerPawn(pursuitTarget) : null;
        bool valid=tracked is { IsValid:true, LifeState:0 };
        bool sameEnemy=valid&&enemy?.Handle==pursuitTarget;
        bool visible=sameEnemy&&bot.IsEnemyVisible;
        Vector3? targetPosition=valid&&tracked!.AbsOrigin is { } at
            ? new(at.X,at.Y,at.Z) : null;
        Vector3? observed=valid&&(tracked!.Flags&1)!=0?targetPosition:null;
        string? weapon=pawn.WeaponServices?.ActiveWeapon?.Value?.DesignerName;
        var gear = ActiveArenaGear(pawn);
        bool melee=IsArenaKnife(gear,weapon);
        bool rifle=actor.Scope.Weapon==TrainingCombatWeapon.Rifle&&gear==gear_slot_t.GEAR_SLOT_RIFLE;
        // A direct chase knows where to navigate, while native line of sight
        // still decides when the bot can aim, fire and resume Attack.
        var perception=new SmarterEnemy(valid?pursuitTarget:0,observed,targetPosition.HasValue,!valid);
        // Only a grounded sighting establishes a floor. Native Attack still
        // tracks the live enemy while a hop is in progress.
        if(observed.HasValue||!valid)actor.PursuitGround=observed;
        var groundContact=actor.PursuitGround;
        // Keep the player's live XY during a hop without treating the
        // temporary airborne height as a new destination floor.
        var directTarget=targetPosition is { } live&&groundContact is { } support
            ? new Vector3(live.X,live.Y,support.Z) : targetPosition;
        actor.LivePursuitTarget=directTarget;
        bool grounded=(pawn.Flags&1)!=0;
        bool elevatedTarget=groundContact is { } elevated && elevated.Z>position.Z+ParkourNavigation.NativeStepHeight;
        if(visible&&targetPosition is { } seenPosition)actor.LastCombatSight=(seenPosition,now);
        // Give an already-active native attack one brief chance to round a
        // corner. The player must still be close to the last genuine sight.
        // No synthetic sight or new Attack call is issued during this grace.
        if(!visible&&sameEnemy&&actor.Phase==ArenaPhase.Combat&&bot.IsAttacking&&(!melee||!elevatedTarget)&&
            targetPosition is { } hidden&&actor.LastCombatSight is { } lastSight&&
            now>=lastSight.At&&now-lastSight.At<=CombatSightGrace&&
            SearchReturn.Near(position,hidden,LocalPursuitDistance,48)&&SearchReturn.Near(hidden,lastSight.Position,48,24))
        {
            actor.MeleeRush=melee&&grounded;
            ObserveArenaEvidence(slot,actor,NativeTaskFeedback.None,position,grounded);
            return false;
        }
        // An incidental native jump can briefly be level with an elevated enemy.
        // Keep the climbing route until grounded, while preserving ongoing combat.
        bool meleeContact = melee && visible && targetPosition is { } contactTarget &&
            (!actor.State.Input.LaunchCommitted || actor.State.Input.Current?.AttackOnly == true) &&
            CanReachArenaKnife(actor, pawn, position, tracked!, contactTarget, now);
        bool canEnterMelee=grounded||actor.Phase==ArenaPhase.Combat;
        bool canFight=visible&&(!melee||meleeContact||canEnterMelee&&(groundContact is not { } seen||seen.Z<=position.Z+24));
        bool deckRoute=melee&&!meleeContact&&grounded&&!elevatedTarget&&!actor.State.Approaching&&!actor.State.NeedsFollowupHop&&
            observed is { } deckTarget&&NeedsMeleeDeckRoute(actor,pawn,position,deckTarget,visible,now);
        if(!valid||meleeContact)actor.MeleeProgress=null;
        bool rifleClimb=rifle&&visible&&actor.Scope.Difficulty>=2&&elevatedTarget&&
            observed is { } rifleTarget&&RifleShotBlocked(actor,pawn,position,enemy!,rifleTarget,now);
        bool followingKnifeRoute = melee && actor.Phase == ArenaPhase.Pursuit &&
            actor.PursuitDestination == PursuitEnd.KnifeContact && actor.PursuitRoute is { } knifeRoute &&
            !SearchReturn.Near(position, knifeRoute.Position, 24, KnifeCorridorArrivalHeight);
        void YieldToCombat()
        {
            bool enteringCombat=actor.Phase!=ArenaPhase.Combat;
            actor.State.YieldToCombat(api,slot,perception,now,()=>FinishParkourApproach(bot,actor));
            actor.AllowCombat=true;
            actor.Phase=ArenaPhase.Combat;
            actor.Goal=null;
            actor.MeleeRush=melee&&visible&&grounded;
            if(actor.MeleeRush)
            {
                bot.IsCrouching=false;
                bot.IsRunning=true;
                bot.SneakTimer.Timestamp=-1;
            }
            // Native Attack can exit while the coordinator still reports
            // Combat. Only the native sight-confirmed live target may rearm it.
            _parkourNative!.ResumeAttack(bot,visible&&(enteringCombat||melee)?perception.Handle:0);
            _parkourNative.Discard(bot.Handle);
            ObserveArenaEvidence(slot,actor,NativeTaskFeedback.None,position,(pawn.Flags&1)!=0);
        }
        bool canReleaseMovement = !actor.State.Input.LaunchCommitted && (!melee || meleeContact || !actor.State.Input.WalkingConnector);
        if(canFight&&!rifleClimb&&(!melee||meleeContact||!elevatedTarget&&!deckRoute&&!followingKnifeRoute&&
            !actor.State.NeedsFollowupHop&&!actor.State.Approaching)&&canReleaseMovement)
        {
            YieldToCombat();
            return false;
        }
        actor.AllowCombat=false;
        Func<Vector3,bool?>? canStrikeFrom = melee && observed is { } strikeTarget
            ? from => TraceArenaKnifeContact(pawn, from, tracked!, strikeTarget) : null;
        bool traversalShortcut=!followingKnifeRoute&&!actor.State.Input.LaunchCommitted&&directTarget is { } routeTarget&&
            ShouldPlanTraversal(actor,pawn,position,routeTarget,now,grounded);
        if(directTarget is { } distant&&(followingKnifeRoute||!SearchReturn.Near(position,distant,LocalPursuitDistance,float.PositiveInfinity))&&
            !actor.State.Input.LaunchCommitted&&!actor.State.FollowsGroundRouteTo(distant)&&!actor.State.FollowsJumpRouteTo(distant)&&
            (followingKnifeRoute||!traversalShortcut))
        {
            // Retain native ground pursuit when the combined graph has no
            // shorter traversal candidate, including verified knife corridors.
            if(actor.State.Approaching||actor.State.OwnsInput||actor.State.Planning)
                actor.State.Cancel(api,slot,()=>FinishParkourApproach(bot,actor));
            PursueDirectly(slot,actor,bot,pawn,position,distant,now,grounded,
                seekPlatformBase:melee&&(elevatedTarget||followingKnifeRoute),canStrikeFrom:canStrikeFrom);
            return false;
        }
        if(actor.State.Input.Current?.Motion is { } contract &&
            !contract.IsCompatible(CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("sv_gravity")?.GetPrimitiveValue<float>()??0,
                CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("sv_jump_impulse")?.GetPrimitiveValue<float>()??0,
                CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("sv_airaccelerate")?.GetPrimitiveValue<float>()??0))
            actor.State.Cancel(api,slot,()=>FinishParkourApproach(bot,actor));
        var motion=new SmarterMotion(position,new(pawn.AbsVelocity.X,pawn.AbsVelocity.Y),pawn.EyeAngles.Y,grounded);
        bool Move(Vector3 goal)
        {
            actor.Phase=ArenaPhase.Approach;actor.AllowCombat=false;actor.Goal=goal;
            bool issued=_parkourNative!.EnsureMoveTo(bot,goal);
            return issued||_parkourNative.OwnsGoal(bot,goal);
        }
        NavigationIngressGoal? knifeApproach=null;
        var inputFrame=actor.State.Tick(api,slot,motion,perception,true,now,
            (lastSeen,input)=>_parkourRoutes.Plan(pawn,position,lastSeen,input,canStrikeFrom,initialYaw:pawn.EyeAngles.Y,
                onKnifeApproach:route=>knifeApproach=route),
            jump=>PlatformGround.HasRunup(pawn,position,jump),
            jump=>PlatformGround.FindRunup(pawn,position,jump),Move,
            ()=>FinishParkourApproach(bot,actor),
            goal=>_parkourNative!.Observe(bot,goal,position,actor.State.ApproachTolerance,
                arrivalHeightTolerance:actor.State.ApproachHeightTolerance),
            (jump,launch,velocity)=>PlatformGround.InspectLaunch(pawn,jump,launch,velocity),
            (jump,landed)=>PlatformGround.HasGroundLane(pawn,landed,jump.Landing),
            (landed,destination)=>PlatformGround.HasGroundLane(pawn,landed,destination)||
                PlatformJumpCatalog.ForMap(Server.MapName).Navigation?.CanWalk(landed,destination)==true,
            (from,entry)=>PlatformGround.HasGroundLane(pawn,from,entry),approachDisconnected:deckRoute||traversalShortcut,
            nativeLadderActive:goal=>_parkourNative!.HasActiveLadder(bot,goal));
        if(knifeApproach is { } contactRoute&&directTarget is { } corridorTarget&&actor.State.Approaching&&
            !SearchReturn.Near(position,corridorTarget,LocalPursuitDistance,float.PositiveInfinity))
        {
            // Transfer the verified native corridor with its already-issued
            // first goal. Pursuit retains it through brief contact-ray misses.
            actor.State.Cancel(api,slot,()=>{});
            actor.Phase=ArenaPhase.Pursuit;
            actor.PlannedPursuitTarget=corridorTarget;
            actor.PursuitRoute=contactRoute;
            actor.PursuitDestination=PursuitEnd.KnifeContact;
            actor.PursuitCheckpoint=0;
            actor.NextPursuitPlanAt=now+.75f;
            actor.NextPursuitGoalAt=now+.2f;
            PursueDirectly(slot,actor,bot,pawn,position,corridorTarget,now,grounded,
                seekPlatformBase:true,canStrikeFrom:canStrikeFrom);
            return false;
        }
        if(inputFrame)
        {
            actor.Phase=actor.State.GroundConnectorFrame?ArenaPhase.Approach:ArenaPhase.Traverse;
            // The input lease still owns movement and stance. Only native
            // perception, aiming and weapon timing return after actual lift-off.
            if (!motion.Grounded && actor.State.Input.Active)
            {
                // An owned takeoff can leave native sight stale until Update
                // resumes. A real hit-entity trace can open that update window;
                // only native sight can authorize the subsequent Attack.
                bool airContact = actor.State.AttackHopFrame && (meleeContact || !visible && melee &&
                    targetPosition is { } airTarget && CanReachArenaKnife(actor, pawn, position, tracked!, airTarget, now));
                if ((actor.State.AttackHopFrame ? airContact : visible) &&
                    actor.State.Input.TryEnableAirCombat(api, slot) && visible)
                    _parkourNative!.ResumeAttack(bot, perception.Handle);
            }
            ObserveArenaEvidence(slot,actor,NativeTaskFeedback.None,position,motion.Grounded);
            RecordArenaTask(slot,actor,actor.State.LastOutcome.ToString());
            return true;
        }
        if(actor.State.Approaching)
        {
            actor.Phase=ArenaPhase.Approach;
            bot.IsRunning=true;
            var approachFeedback=_parkourNative!.Observe(bot,actor.Goal!.Value,position,actor.State.ApproachTolerance,
                arrivalHeightTolerance:actor.State.ApproachHeightTolerance);
            ObserveArenaEvidence(slot,actor,approachFeedback,position,motion.Grounded);
            RecordArenaTask(slot,actor,approachFeedback.ToString());
            return false;
        }
        bool followingGroundApproach=actor.Phase==ArenaPhase.Pursuit&&actor.Goal.HasValue;
        bool holdingBelowPlatform=actor.Phase==ArenaPhase.Blocked&&(elevatedTarget||actor.State.NeedsFollowupHop);
        if((actor.State.Planning||actor.State.NoRoute)&&directTarget is { } farTarget&&
            !SearchReturn.Near(position,farTarget,LocalPursuitDistance,float.PositiveInfinity))
        {
            // A speculative shortcut can wait for collision budget or fail.
            // Keep making progress on the verified ground approach meanwhile.
            PursueDirectly(slot,actor,bot,pawn,position,farTarget,now,grounded,
                seekPlatformBase:melee&&elevatedTarget,canStrikeFrom:canStrikeFrom);
            RecordArenaTask(slot,actor,actor.State.PlanReason??"ground_route_fallback");
            return false;
        }
        if (actor.State.Planning&&!followingGroundApproach&&!holdingBelowPlatform)
        {
            // A queued path has no result yet. Keep one native hold goal so
            // a stale native goal cannot carry this bot away from the climb.
            if (actor.Phase != ArenaPhase.Planning)
            {
                actor.Phase = ArenaPhase.Planning;
                actor.Goal = position;
                _parkourNative!.EnsureMoveTo(bot, position);
            }
            return false;
        }
        if (canFight&&(!melee||!actor.State.NeedsFollowupHop))
        {
            YieldToCombat();
            return false;
        }
        if(actor.State.WaitingForGroundRetry||elevatedTarget&&actor.State.NoRoute)
        {
            if(followingGroundApproach&&melee&&actor.PursuitDestination==PursuitEnd.PlatformBase&&actor.PursuitRoute is { } route&&
                (actor.PursuitCheckpoint<(route.Corridor?.Count??0)||!SearchReturn.Near(position,route.Position,24,18)))
            {
                PursueDirectly(slot,actor,bot,pawn,position,directTarget,now,grounded,seekPlatformBase:true);
                return false;
            }
            if (melee && visible && actor.State.NoRoute && observed is { } hopTarget &&
                TryStartArenaKnifeHop(actor, pawn, bot, tracked!, hopTarget, motion, api, slot, now))
            {
                actor.Phase = ArenaPhase.Traverse;
                ObserveArenaEvidence(slot, actor, NativeTaskFeedback.None, position, grounded);
                return true;
            }
            // A walk route, checked jump, and supported platform base have
            // already been considered. An elevated MoveTo here would let
            // the native follower keep jumping into the same obstacle.
            if(actor.Goal.HasValue)FinishParkourApproach(bot,actor);
            actor.Phase=ArenaPhase.Blocked;
            ObserveArenaEvidence(slot,actor,NativeTaskFeedback.None,position,grounded);
            RecordArenaTask(slot,actor,actor.State.PlanReason??"no_route");
            return false;
        }
        if(actor.State.Planning&&(holdingBelowPlatform||elevatedTarget&&followingGroundApproach))
            return false;
        PursueDirectly(slot,actor,bot,pawn,position,directTarget,now,grounded);
        return false;
    }

    private bool TryStartArenaKnifeHop(ParkourPawn actor, CCSPlayerPawn pawn, CCSBot bot, CCSPlayerPawn enemy,
        Vector3 target, SmarterMotion motion, IBotControllerApi api, int slot, float now)
    {
        if (now < actor.NextKnifeHopAt || !motion.Grounded || motion.Velocity.LengthSquared() > 1 ||
            pawn.MoveType != MoveType_t.MOVETYPE_WALK || !SearchReturn.Near(motion.Position, target, 80, 128)) return false;

        actor.NextKnifeHopAt = now + .25f;
        var impulse = CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("sv_jump_impulse")?.GetPrimitiveValue<float>() ?? 0;
        var gravity = CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("sv_gravity")?.GetPrimitiveValue<float>() ?? 0;
        var hop = PlatformJump.CreateAttackHop(motion.Position, impulse, gravity);
        if (hop?.Flight is not { Count: > 2 } flight || PlatformGround.SupportedPoint(pawn, motion.Position, 8) is null)
            return false;
        int apex = flight.Count / 2;
        bool canStrike = false;
        for (int i = 1; i <= 3; i++)
        {
            var contact = TraceArenaKnifeContact(pawn, flight[apex * i / 3], enemy, target);
            if (contact is null) break;
            if (contact == true) { canStrike = true; break; }
        }
        if (!canStrike) return false;
        actor.NextKnifeHopAt = now + 1.25f;
        return actor.State.TryStartAttackHop(api, slot, motion, hop, now, () => FinishParkourApproach(bot, actor),
            (jump, launch, velocity) => PlatformGround.InspectLaunch(pawn, jump, launch, velocity));
    }

    private bool ShouldPlanTraversal(ParkourPawn actor,CCSPlayerPawn pawn,Vector3 position,Vector3 target,float now,bool grounded)
    {
        if(actor.Shortcut is { } cached&&now<cached.Until&&SearchReturn.Near(position,cached.Start,128,24)&&
            SearchReturn.Near(target,cached.Target,48,24))return cached.HasJump;
        if(!grounded||_shortcutPlanTick==Server.TickCount)return false;
        _shortcutPlanTick=Server.TickCount;
        bool hasJump=PlatformJumpCatalog.ForMap(Server.MapName).Navigation?.HasTraversalShortcut(
            position,target,actor.State.Input,pawn.EyeAngles.Y)==true;
        actor.Shortcut=(position,target,hasJump,now+.75f);
        return hasJump;
    }

    private void PursueDirectly(int slot,ParkourPawn actor,CCSBot bot,CCSPlayerPawn pawn,Vector3 position,
        Vector3? destination,float now,bool grounded,bool seekPlatformBase=false,Func<Vector3,bool?>? canStrikeFrom=null)
    {
        if(destination is not { } target)
        {
            if(actor.Goal.HasValue)FinishParkourApproach(bot,actor);
            actor.Phase=ArenaPhase.Blocked;
            return;
        }
        bool entering=actor.Phase!=ArenaPhase.Pursuit||!actor.Goal.HasValue;
        actor.Phase=ArenaPhase.Pursuit;
        bot.IsRunning=true;
        var navigation=_parkourNative!;
        var previous=actor.Goal.GetValueOrDefault();
        NativeTaskFeedback Observe(Vector3 goal) => navigation.Observe(bot,goal,position,
            arrivalHeightTolerance:actor.PursuitDestination==PursuitEnd.KnifeContact?KnifeCorridorArrivalHeight:24);
        var feedback=entering ? NativeTaskFeedback.None : Observe(previous);
        bool retainPlatformBase=seekPlatformBase&&actor.PursuitDestination==PursuitEnd.PlatformBase&&actor.PursuitRoute.HasValue;
        if(entering)actor.NextPursuitGoalAt=now;
        if(entering&&!retainPlatformBase||actor.PursuitDestination!=PursuitEnd.Player&&!seekPlatformBase)
        {
            actor.PlannedPursuitTarget=null;
            actor.PursuitRoute=null;
            actor.PursuitDestination=PursuitEnd.Player;
            actor.PursuitCheckpoint=0;
            actor.NextPursuitPlanAt=now;
        }
        bool advance=false;
        bool hasCheckpoint=actor.PursuitRoute?.Corridor is { } activeCorridor&&actor.PursuitCheckpoint<activeCorridor.Count;
        if(hasCheckpoint||actor.PursuitDestination!=PursuitEnd.Player||!SearchReturn.Near(position,target,LocalPursuitDistance,float.PositiveInfinity))
        {
            bool knifeRoute=actor.PursuitDestination==PursuitEnd.KnifeContact;
            bool matchingTarget=actor.PlannedPursuitTarget is { } planned&&SearchReturn.Near(planned,target,knifeRoute?24:96,knifeRoute?12:24);
            bool needsRoute=!matchingTarget||feedback==NativeTaskFeedback.Failed;
            if(needsRoute&&grounded&&now>=actor.NextPursuitPlanAt&&_pursuitPlanTick!=Server.TickCount)
            {
                // Like climb planning, permit only one new graph query per
                // server tick, and keep a moving target from resetting it every frame.
                _pursuitPlanTick=Server.TickCount;
                actor.NextPursuitPlanAt=now+.75f;
                bool keepKnifeRoute=knifeRoute&&matchingTarget;
                if(keepKnifeRoute&&TryAdvanceKnifeCorridor(actor,pawn,position,previous))
                {
                    advance=true;
                }
                else
                {
                    ReplanPursuit(actor,pawn,position,target,now,seekPlatformBase,canStrikeFrom,keepKnifeRoute);
                }
            }
            if(actor.PlannedPursuitTarget is null)
            {
                // Scope owns movement already. Hold it until this bot gets
                // its initial planning turn, without sending a cross-map MoveTo.
                if(entering)actor.Goal=position;
                ObserveArenaEvidence(slot,actor,NativeTaskFeedback.Pending,position,grounded);
                return;
            }
        }
        else
        {
            actor.PlannedPursuitTarget=null;
            actor.PursuitRoute=null;
            actor.PursuitCheckpoint=0;
        }
        float checkpointHeight=actor.PursuitDestination==PursuitEnd.KnifeContact?KnifeCorridorArrivalHeight:24;
        if(actor.PursuitDestination!=PursuitEnd.Player&&actor.PursuitRoute is { } endpointRoute)
            target=endpointRoute.Position;
        if(actor.PursuitRoute?.Corridor is { } corridor)
        {
            while(actor.PursuitCheckpoint<corridor.Count&&
                SearchReturn.Near(position,corridor[actor.PursuitCheckpoint].Position,24,checkpointHeight))
            {
                actor.PursuitCheckpoint++;
                advance=true;
            }
            if(actor.PursuitCheckpoint<corridor.Count)target=corridor[actor.PursuitCheckpoint].Position;
        }
        if(entering||advance||now>=actor.NextPursuitGoalAt)
        {
            actor.NextPursuitGoalAt=now+.2f;
            float goalHeight=MathF.Min(checkpointHeight,18);
            bool nearLivePlayer=SearchReturn.Near(position,target,24,goalHeight);
            bool retarget=entering||!SearchReturn.Near(previous,target,24,12)||
                !nearLivePlayer&&SearchReturn.Near(position,previous,24,goalHeight);
            if(retarget||!nearLivePlayer&&(feedback==NativeTaskFeedback.Failed||!navigation.OwnsGoal(bot,previous)))
            {
                // A failed native path can still claim its old MoveTo goal.
                // Retire that exact task so retrying the same target rebuilds it.
                if(!retarget&&feedback==NativeTaskFeedback.Failed)
                {
                    actor.NextPursuitGoalAt=now+.75f;
                    navigation.Retire(bot);
                }
                actor.Goal=target;
                navigation.EnsureMoveTo(bot,target);
                feedback=Observe(target);
            }
        }
        ObserveArenaEvidence(slot,actor,feedback,position,grounded);
    }

    private static bool TryAdvanceKnifeCorridor(ParkourPawn actor,CCSPlayerPawn pawn,Vector3 position,Vector3 failed)
    {
        if(actor.PursuitRoute is not { Corridor: { } corridor } route||actor.PursuitCheckpoint>=corridor.Count||
            corridor[actor.PursuitCheckpoint].Position!=failed)return false;
        int nextIndex=actor.PursuitCheckpoint+1;
        var next=nextIndex<corridor.Count?corridor[nextIndex].Position:route.Position;
        // Skip a failed intermediate waypoint only if the next point on the
        // same corridor is actually reachable over supported ground.
        if(!SearchReturn.Near(position,next,PlatformJumpInput.GroundConnectorMaxDistance,ParkourNavigation.NativeStepHeight)||
            !PlatformGround.HasGroundLane(pawn,position,next))return false;
        actor.PursuitCheckpoint=nextIndex;
        return true;
    }

    private void ReplanPursuit(ParkourPawn actor,CCSPlayerPawn pawn,Vector3 position,Vector3 target,float now,
        bool seekPlatformBase,Func<Vector3,bool?>? canStrikeFrom,bool keepKnifeRoute)
    {
        var ground=PlatformJumpCatalog.GroundNavigation(Server.MapName);
        try
        {
            var route=ground?.FindShortestGroundRoute(position,target);
            var endpoint=PursuitEnd.Player;
            if(route is null&&seekPlatformBase&&ground is not null)
            {
                if(canStrikeFrom is not null)
                {
                    route=_parkourRoutes!.FindGroundStrikeApproach(pawn,ground,position,target,canStrikeFrom);
                    if(route.HasValue)endpoint=PursuitEnd.KnifeContact;
                }
                if(route is null&&!keepKnifeRoute)
                {
                    route=SmarterJumpRoutes.FindPursuitPlatformBase(pawn,ground,position,target);
                    if(route.HasValue)endpoint=PursuitEnd.PlatformBase;
                }
            }
            // A transient miss on a future knife ray cannot invalidate an
            // already verified detour to the same ledge.
            if(route is null&&(keepKnifeRoute||actor.PursuitDestination==PursuitEnd.PlatformBase))return;
            actor.PlannedPursuitTarget=target;
            actor.PursuitRoute=route;
            actor.PursuitDestination=endpoint;
            actor.PursuitCheckpoint=0;
        }
        catch(PlatformGround.PlanningDeferred)
        {
            // An exhausted trace budget cannot rule out the walking route.
            actor.NextPursuitPlanAt=now+.0625f;
        }
    }

    private void FailArenaRuntime(int slot,Exception error)
    {
        if(!_parkourFailed)Logger.LogError(error,"aim.ai.task_failed slot={Slot}; training cannot continue with an unowned native Hunt",slot);
        _parkourFailed=true;
        if(CounterStrikeSharp.API.Modules.Cvars.ConVar.Find("bot_stop") is { } stop)stop.StringValue="1";
        var failedScope=_parkourPawns.TryGetValue(slot,out var actor)?actor.Scope:null;
        // Initialization can fail before the first actor is added. The valid
        // published scope still identifies the session that must be stopped.
        if(failedScope is null)
        {
            try { failedScope=TrainingSearchScope.Decode(_searchScope?.Invoke(slot)); }
            catch(Exception scopeError){Logger.LogWarning(scopeError,"aim.ai.failure_scope_unavailable slot={Slot}",slot);}
        }
        _failedArenaSession=failedScope is not null?ArenaSession(failedScope.Key):null;
        string? nonce=failedScope?.Key.Split(':')[0];
        foreach(int current in _parkourPawns.Keys.ToArray())
        {
            try { CancelParkour(current); }
            catch(Exception cleanupError){Logger.LogError(cleanupError,"aim.ai.failure_cleanup_failed slot={Slot}",current);}
        }
        if(nonce is not null&&System.Text.RegularExpressions.Regex.IsMatch(nonce,"^[A-Za-z0-9_-]{1,128}$"))
            Server.ExecuteCommand($"cs2gg_aim_ai_receipt {nonce} failed");
        else Server.ExecuteCommand("bot_stop 1");
    }

    private void RecordArenaTask(int slot,ParkourPawn actor,string feedback)
    {
        bool progress = actor.Phase is ArenaPhase.Pursuit or ArenaPhase.Approach or ArenaPhase.Planning;
        if (progress && !Logger.IsEnabled(LogLevel.Debug)) return;
        var evidence=(actor.Phase,feedback,actor.Goal,actor.State.PlanReason);
        if(actor.LastEvidence==evidence)return;
        actor.LastEvidence=evidence;
        Logger.Log(progress ? LogLevel.Debug : LogLevel.Information,
            "aim.ai.task slot={Slot} scope={Scope} phase={Phase} feedback={Feedback} goal={Goal} reason={Reason}",
            slot,actor.Scope.Key,actor.Phase,feedback,actor.Goal,actor.State.PlanReason);
    }

    private void FinishParkourApproach(CCSBot bot,ParkourPawn actor)
    {
        if(actor.Goal.HasValue)_parkourNative?.Retire(bot);
        actor.Goal=null;_parkourNative?.DiscardRoute(bot.Handle);
    }
    private void CancelParkour(int slot)
    {
        if(!_parkourPawns.TryGetValue(slot,out var actor))return;
        _parkourRoutes?.Forget(actor.Pawn);
        EndArenaEvidence(slot,actor,"task-lifetime-ended");
        _parkourPawns.Remove(slot);
        if(_botController is not IBotControllerApi api)return;
        var pawn=Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value;
        bool same=pawn?.IsValid!=true||pawn.Handle==actor.Pawn;
        void Finish()
        {
            // A new ingress can already own the same native XYZ on a reused
            // pawn. Old scope teardown must not retire that generation's route.
            if(pawn?.IsValid==true&&pawn.LifeState==0&&pawn.Handle==actor.Pawn&&
                (_trainingMovementOwner?.Invoke(slot)??0)!=1&&pawn.Bot is { } bot)
                FinishParkourApproach(bot,actor);
        }
        actor.State.Cancel(api,slot,Finish,same);
        if(actor.Phase==ArenaPhase.Pursuit)Finish();
        if(actor.Bot!=0)_parkourNative?.Discard(actor.Bot);
    }
    private void ResetParkour()
    {
        foreach(int slot in _parkourPawns.Keys.ToArray())CancelParkour(slot);
        // Native function bindings belong to the loaded server module. Round
        // and map transitions must not decode the entry that ingress detours.
        _parkourRoutes=null;_parkourMap=null;_parkourFailed=false;_failedArenaSession=null;
        _shortcutPlanTick=int.MinValue;
    }
}
