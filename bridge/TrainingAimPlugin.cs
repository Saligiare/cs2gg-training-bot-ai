using System.Text.RegularExpressions;
using System.Globalization;
using System.Numerics;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Core.Plugin;
using CounterStrikeSharp.API.Core.Plugin.Host;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace CS2GGTrainingAim;

// Training places bots and gives out-of-area bots a return destination.
// The upstream modules and CS2 own movement and combat.
public sealed partial class TrainingAimPlugin : BasePlugin {
    public override string ModuleName => "CS2GG Training Aim";
    public override string ModuleVersion => "3.0.0-unreleased";
    public override string ModuleAuthor => "CS2GG";
    private IBotControllerApi? _controller;
    private NativeIngressNavigation? _searchNavigation;
    private Vector3 _spawn;
    private int _humanSlot;
    private int _difficulty;
    private Func<nint,nint>? _meleeRushPawn;
    private string _ready="",_session="",_epoch="",_map="",_weapon="knife";
    private LockTarget WeaponLockTarget => _weapon=="knife"?LockTarget.Slot3:LockTarget.Slot1;
    private bool _active,_paused;
    private string _regionNonce="",_regionEpoch="";
    private readonly Dictionary<int,Vector2[]> _regions=[];
    private float _nextCheck;
    private sealed class TrainingBot(int slot, uint controller, int generation, Vector3 placedPosition) {
        public int Slot { get; } = slot;
        public uint Controller { get; } = controller;
        public nint Pawn { get; set; }
        public int SpawnCount { get; set; }
        public nint Bot { get; set; }
        public int Generation { get; } = generation;
        public Vector3 PlacedPosition { get; } = placedPosition;
        public string? SearchScope { get; set; }
        public bool PlacementAcknowledged { get; set; }
        public bool Released { get; set; }
        public bool ProfileReported { get; set; }
        public int ProfileAttempts { get; set; }
        public float NextProfileCheck { get; set; }
        public int MovementOwner(bool paused) => paused ? 2 : Released ? 0 : 1;
    }
    private sealed record PendingPlacement(uint Controller);
    private readonly Dictionary<int,TrainingBot> _actors=[];
    private readonly Dictionary<int,PendingPlacement> _pendingPlacements=[];
    // Keep a tombstone after death: a delayed registration from the previous
    // life must not attach its released state to a new pawn in the same slot.
    private readonly Dictionary<int,int> _placementGenerations=[];
    private readonly Dictionary<string,(string Before,string Applied)> _settings=[];
    private static bool Token(string value)=>Regex.IsMatch(value,"^[A-Za-z0-9_-]{1,128}$");
    private static bool ServerCommand(CCSPlayerController? caller,CommandInfo command,int count)=>command.ArgCount==count
        && (caller is null || caller.IsValid && CommandSourcePolicy.Accepts(caller.Slot,true,caller.IsBot));
    public override void Load(bool hotReload) {
        TrainingAiEvidence.Reset();
        Capabilities.RegisterPluginCapability(new PluginCapability<Func<int,int>>("cs2gg:movement-owner"),
            () => MovementOwner);
        Capabilities.RegisterPluginCapability(new PluginCapability<Func<int,bool>>("cs2gg:parkour-enabled"),
            () => slot => ReleasedActor(slot)!=null);
        Capabilities.RegisterPluginCapability(new PluginCapability<Func<int,string?>>("cs2gg:search-scope"),
            () => slot => ReleasedActor(slot)?.SearchScope);
        Capabilities.RegisterPluginCapability(new PluginCapability<Func<int,(int Difficulty,bool Rifle)>>("cs2gg:combat-settings"),
            () => CombatSettings);
        Capabilities.RegisterPluginCapability(new PluginCapability<Func<int,nint>>("cs2gg:direct-pursuit-target"),
            () => DirectPursuitTarget);
        var baseDirectory=EmbeddedHost.EnsureBaseDirectory(Path.Join(Application.RootDirectory,"api","CounterStrikeSharp.API.dll"));
        Logger.LogInformation("aim.ai.host baseDirectory={BaseDirectory} root={Root}",baseDirectory,Application.RootDirectory);
        AddCommand("cs2gg_aim_probe","Check upstream Bot Improver",Probe);
        AddCommand("cs2gg_aim_start","Start training configuration",Start);
        AddCommand("cs2gg_aim_opening","Plan opening approach hints",Opening);
        AddCommand("cs2gg_aim_region","Stage an XY movement outline",StageRegion);
        AddCommand("cs2gg_aim_actor","Register placed training pawn",RegisterActor);
        AddCommand("cs2gg_aim_search","Update a registered bot's search area status",UpdateSearchArea);
        AddCommand("cs2gg_aim_stop","Stop training configuration",(caller,c)=>{if(ServerCommand(caller,c,2)&&c.GetArg(1)==_session)Stop();});
        AddCommand("cs2gg_aim_pause","Pause training configuration",(caller,c)=>{
            if(ServerCommand(caller,c,4)&&c.GetArg(1)==_session&&c.GetArg(2)==_epoch){
                _paused=c.GetArg(3)!="0";
                if(!_paused)_nextCheck=0;
            }
        });
        RegisterListener<Listeners.OnTick>(CheckActors);
        RegisterListener<Listeners.OnMapEnd>(()=>{Stop();_ready="";_map="";});
        RegisterEventHandler<EventPlayerDeath>((e,_)=>{
            var player=e.Userid;
            if(_active&&player?.IsValid==true&&!player.IsBot&&player.Slot==_humanSlot) {
                var nonce=_session;var deadEpoch=_epoch;Stop();
                Server.ExecuteCommand($"cs2gg_aim_player_dead {nonce} {deadEpoch}");
                return HookResult.Continue;
            }
            if(!_active||player?.IsValid!=true||!player.IsBot||!_actors.TryGetValue(player.Slot,out var actor)||
                actor.Controller!=player.EntityHandle.Raw)return HookResult.Continue;
            var session=_session;var epoch=_epoch;var slot=player.Slot;var handle=player.EntityHandle.Raw;
            var pending=AwaitReplacement(slot,actor);
            if(_paused)return HookResult.Continue;
            AddTimer(.15f,()=>{
                if(_active&&!_paused&&_session==session&&_epoch==epoch&&
                    _pendingPlacements.TryGetValue(slot,out var current)&&ReferenceEquals(current,pending)&&
                    player.IsValid&&player.IsBot&&player.EntityHandle.Raw==handle&&player.PlayerPawn.Value?.LifeState!=0)player.Respawn();
            });
            return HookResult.Continue;
        });
    }
    public override void Unload(bool hotReload) {
        Stop();
        _searchNavigation?.Dispose();
        _searchNavigation=null;
    }
    private void Reply(string nonce,string state)=>Server.ExecuteCommand($"cs2gg_aim_ai_receipt {nonce} {state}");
    private void Probe(CCSPlayerController? caller,CommandInfo c) {
        if(!ServerCommand(caller,c,3)||!Token(c.GetArg(1))||c.GetArg(2)!=Server.MapName)return;
        var nonce=c.GetArg(1);_ready="";
        try {
            _controller=new PluginCapability<IBotControllerApi>("botcontroller:api").Get();
            if(_controller?.ApiVersion!=1)throw new InvalidOperationException("BotController API version 1 is required.");
            var contexts=EmbeddedHost.Plugins(Application.Instance).GetLoadedPlugins().ToArray();
            var loaded=contexts.Where(p=>p.State==PluginState.Loaded).Select(p=>Path.GetFileNameWithoutExtension(p.FilePath)).ToHashSet(StringComparer.Ordinal);
            var missing=UpstreamRuntime.RequiredPlugins.Where(name=>!loaded.Contains(name)).ToArray();
            Logger.LogInformation("aim.ai.upstream version=1.4.9 movement=native modules={Modules} missing={Missing}",string.Join(',',loaded.Order()),string.Join(',',missing));
            if(missing.Length>0)throw new InvalidOperationException("Upstream plugin unavailable: "+string.Join(',',missing));
            // Both adapters decode the original MoveTo instructions. Resolve
            // ingress before Smarter installs its detour, then attach ingress
            // callbacks without scanning or decoding the patched entry again.
            try { _meleeRushPawn = new PluginCapability<Func<nint,nint>>("cs2gg:melee-rush-pawn").Get(); }
            catch (KeyNotFoundException) { _meleeRushPawn = null; }
            _searchNavigation ??= CreateIngressNavigation();
            var taskReady=new PluginCapability<Func<bool>>("cs2gg:arena-task-ready").Get();
            if(taskReady?.Invoke()!=true)throw new InvalidOperationException("Smarter arena task driver is unavailable.");
            PlatformJumpCatalog.GroundNavigation(Server.MapName);
            _searchNavigation.InstallHooks();
            foreach(var name in new[]{"fps_max","fps_max_ui","engine_no_focus_sleep","mat_vsync","mp_bot_ai_bt"})
                Logger.LogInformation("aim.ai.setting name={Name} value={Value}",name,ConVar.Find(name)?.StringValue??"unavailable");
            _ready=nonce;Reply(nonce,"ready");
        } catch(Exception error) { Logger.LogError(error,"aim.ai.probe failed");Reply(nonce,"failed"); }
    }
    private void Start(CCSPlayerController? caller,CommandInfo c) {
        if(!ServerCommand(caller,c,11)||c.GetArg(1)!=_ready||!Token(c.GetArg(2))||c.GetArg(3)!=Server.MapName
            ||!int.TryParse(c.GetArg(4),out var player)||player is <0 or >64
            ||!int.TryParse(c.GetArg(5),out var difficulty)||difficulty is <0 or >3||c.GetArg(6) is not("knife" or "rifle")
            ||!Coordinate(c.GetArg(7),out var x)||!Coordinate(c.GetArg(8),out var y)||!Coordinate(c.GetArg(9),out var z)
            ||!int.TryParse(c.GetArg(10),out int areaCount)||areaCount is <0 or >32)return;
        if(areaCount>0&&(_regionNonce!=_ready||_regionEpoch!=c.GetArg(2)||_regions.Count!=areaCount||
            Enumerable.Range(0,areaCount).Any(i=>!_regions.ContainsKey(i)))){Reply(_ready,"failed");return;}
        var area=new TrainingMovementArea(new(x,y,z),Enumerable.Range(0,areaCount).Select(i=>_regions[i]).ToArray());
        if(!area.Contains(new(x,y,z))){Reply(_ready,"failed");return;}
        _regions.Clear();
        Stop();_humanSlot=player;_session=_ready;_epoch=c.GetArg(2);_map=Server.MapName;_weapon=c.GetArg(6);
        _spawn=new Vector3(x,y,z);_difficulty=difficulty;
        try {
            var configuration=Path.Join(Application.RootDirectory,"..","cs2gg_bot_improver","cfg","my_bot_ffa_config.cfg");
            foreach(var (name,value) in UpstreamRuntime.ReadSettings(File.ReadAllLines(configuration)))Set(name,value);
            Set("bot_difficulty",difficulty.ToString());Set("custom_bot_difficulty",difficulty.ToString());
            Set("sv_compute_per_bot_difficulty","false");
            // Training equips the selected knife or rifle when placing each bot.
            Set("bot_randombuy","0");
            // Use the legacy native AI and keep all Training bots on the same
            // side, including when the previous map was in free-for-all mode.
            Set("mp_bot_ai_bt","");
            Set("mp_teammates_are_enemies","0");
            // Native team-spawn counts must not cap a 20-bot custom room.
            // Training immediately places each pawn at its shared saved pool.
            Set("mp_randomspawn","1");Set("mp_randomspawn_los","0");
            Set("mp_death_drop_defuser","0");
            _searchNavigation?.ResetEvidence();
            _active=true;_paused=false;_nextCheck=0;
            Logger.LogInformation("aim.ai.started session={Session} epoch={Epoch} player={Player} difficulty={Difficulty} weapon={Weapon} movement=native navigation=direct_pursuit",
                _session,_epoch,player,difficulty,_weapon);
            TrainingAiEvidence.Write($"aim.ai.difficulty session={_session} epoch={_epoch} requestedDifficulty={_difficulty} {DifficultySettings()}");
            Reply(_session,"running");
        } catch(Exception error) { Logger.LogError(error,"aim.ai.start failed");Stop();Reply(_session,"failed"); }
    }
    private void StageRegion(CCSPlayerController? caller,CommandInfo c) {
        if(!ServerCommand(caller,c,5)||c.GetArg(1)!=_ready||!Token(c.GetArg(2))||
            !int.TryParse(c.GetArg(3),out int index)||index is <0 or >=32||
            TrainingMovementArea.ParsePolygon(c.GetArg(4)) is not { } points)return;
        if(index==0){_regions.Clear();_regionNonce=_ready;_regionEpoch=c.GetArg(2);}
        if(_regionNonce==_ready&&_regionEpoch==c.GetArg(2))_regions[index]=points;
    }
    private void Set(string name,string value) {
        var cvar=ConVar.Find(name);
        if(cvar is null){Logger.LogWarning("aim.ai.setting unavailable name={Name}",name);return;}
        if(!_settings.ContainsKey(name))_settings[name]=(cvar.StringValue,cvar.StringValue);
        cvar.StringValue=value;
        _settings[name]=(_settings[name].Before,cvar.StringValue);
    }
    private void RegisterActor(CCSPlayerController? caller,CommandInfo c) {
        if(!ServerCommand(caller,c,8)||!_active||c.GetArg(1)!=_session||c.GetArg(2)!=_epoch||
            !int.TryParse(c.GetArg(3),out var slot)||slot is <0 or >64||
            !int.TryParse(c.GetArg(4),out var generation)||generation<=0||
            !Coordinate(c.GetArg(5),out var x)||!Coordinate(c.GetArg(6),out var y)||!Coordinate(c.GetArg(7),out var z))return;
        var player=Utilities.GetPlayerFromSlot(slot);var pawn=player?.PlayerPawn.Value;
        if(player?.IsValid!=true||!player.IsBot)return;
        var position=new Vector3(x,y,z);
        if(_placementGenerations.TryGetValue(slot,out var previous)&&generation<=previous) {
            if(generation==previous&&_actors.TryGetValue(slot,out var accepted)&&accepted.PlacementAcknowledged&&
                accepted.Controller==player.EntityHandle.Raw&&accepted.PlacedPosition==position&&
                SameLife(accepted,pawn))ReplyActor(accepted);
            return;
        }
        RemoveActor(slot);
        if(pawn?.Bot is { } previousBot)_searchNavigation?.Forget(previousBot.Handle);
        _pendingPlacements.Remove(slot);
        _placementGenerations[slot]=generation;
        _actors[slot]=new TrainingBot(slot,player.EntityHandle.Raw,generation,position);
        TrainingAiEvidence.Write(FormattableString.Invariant($"aim.ai.register session={_session} epoch={_epoch} slot={slot} generation={generation} requested={position:F1}"));
    }
    private static string DifficultySettings() => string.Join(' ', new[]{
        "bot_difficulty","custom_bot_difficulty","sv_compute_per_bot_difficulty","sv_auto_adjust_bot_difficulty"
    }.Select(name=>$"{name}={ConVar.Find(name)?.StringValue??"unavailable"}"));

    private void ReportBotProfile(TrainingBot actor,float now) {
        if(actor.ProfileReported||now<actor.NextProfileCheck)return;
        actor.NextProfileCheck=now+.25f;
        actor.ProfileAttempts++;
        string unavailable="not_ready";
        try {
            if(_controller is { } controller&&controller.GetBotProfile(actor.Slot,out var profile)) {
                actor.ProfileReported=true;
                int expectedMask=1<<_difficulty;
                string status=profile.Difficulty==expectedMask?"matched_mask":"mismatched_mask";
                var evidence=FormattableString.Invariant($"aim.ai.profile session={_session} epoch={_epoch} slot={actor.Slot} generation={actor.Generation} pawn={actor.Pawn:x} spawnCount={actor.SpawnCount} status={status} requestedDifficulty={_difficulty} expectedMask={expectedMask} difficultyMask={profile.Difficulty} skill={profile.Skill:0.######} reaction={profile.ReactionTime:0.######} attackDelay={profile.AttackDelay:0.######} lookAccelAtk={profile.LookAccelAtk:0.######} lookStiffAtk={profile.LookStiffAtk:0.######} lookDampAtk={profile.LookDampAtk:0.######} attempts={actor.ProfileAttempts} {DifficultySettings()}");
                TrainingAiEvidence.Write(evidence);
                Logger.LogInformation("{ProfileEvidence}",evidence);
                return;
            }
        } catch(Exception error) { unavailable=error.GetType().Name; }
        if(actor.ProfileAttempts<8)return;
        actor.ProfileReported=true;
        var failure=$"aim.ai.profile session={_session} epoch={_epoch} slot={actor.Slot} generation={actor.Generation} pawn={actor.Pawn:x} spawnCount={actor.SpawnCount} status=unavailable requestedDifficulty={_difficulty} attempts={actor.ProfileAttempts} reason={unavailable} {DifficultySettings()}";
        TrainingAiEvidence.Write(failure);
        Logger.LogWarning("{ProfileEvidence}",failure);
    }
    private void ReplyActor(TrainingBot actor) =>
        Server.ExecuteCommand($"cs2gg_aim_actor_bound {_session} {_epoch} {actor.Slot} {actor.Generation}");
    private void SetSearchScope(TrainingBot actor) {
        actor.SearchScope ??= new TrainingSearchScope($"{_session}:{_epoch}:{actor.Generation}",_map,actor.Pawn,
            _spawn,[],_weapon=="knife" ? TrainingCombatWeapon.Knife : TrainingCombatWeapon.Rifle,_difficulty).Encode();
    }
    private static bool Coordinate(string value,out float coordinate) =>
        float.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out coordinate)
        && float.IsFinite(coordinate) && Math.Abs(coordinate)<=32768;

    private void UpdateSearchArea(CCSPlayerController? caller, CommandInfo command)
    {
        if (!ServerCommand(caller, command, 5) || !_active || command.GetArg(1) != _session ||
            command.GetArg(2) != _epoch || !int.TryParse(command.GetArg(3), out int slot) ||
            !_actors.TryGetValue(slot, out var actor) || command.GetArg(4) is not ("0" or "1"))
            return;

        // Older scripts may still report area membership. It never changes
        // bot ownership or the live target.
    }
    private void ApplyWeapon(int slot)=>_controller?.Lock(slot,WeaponLockTarget);
    private PendingPlacement AwaitReplacement(int slot,TrainingBot actor) {
        TrainingAiEvidence.Write(FormattableString.Invariant($"aim.ai.await_placement session={_session} epoch={_epoch} slot={slot} generation={actor.Generation}"));
        RemoveActor(slot);
        return _pendingPlacements[slot]=new(actor.Controller);
    }
    private static CCSPlayerController? RegisteredController(int slot,uint handle) =>
        Utilities.GetPlayerFromSlot(slot) is {IsValid:true,IsBot:true} player&&player.EntityHandle.Raw==handle ? player : null;
    private static bool SameLife(TrainingBot actor,CCSPlayerPawn? pawn) =>
        pawn is {IsValid:true,LifeState:0}&&pawn.Handle==actor.Pawn&&pawn.NumSpawns==actor.SpawnCount;
    private TrainingBot? ReleasedActor(int slot) =>
        _active&&!_paused&&_actors.TryGetValue(slot,out var actor)&&actor.Released&&
        SameLife(actor,RegisteredController(slot,actor.Controller)?.PlayerPawn.Value) ? actor : null;
    private (int Difficulty,bool Rifle) CombatSettings(int slot) {
        if(!_active||_paused||_map!=Server.MapName||!_actors.TryGetValue(slot,out var actor)||
            RegisteredController(slot,actor.Controller)?.PlayerPawn.Value is not {IsValid:true,LifeState:0} pawn||
            actor.Pawn!=0&&!SameLife(actor,pawn))return (-1,false);
        return (_difficulty,_weapon=="rifle");
    }
    private int MovementOwner(int slot) {
        if(!_active)return 0;
        if(_actors.TryGetValue(slot,out var actor)) {
            var player=RegisteredController(slot,actor.Controller);
            if(player is null)return 0;
            if(actor.Pawn!=0&&!SameLife(actor,player.PlayerPawn.Value))return 2;
            return actor.MovementOwner(_paused);
        }
        return _pendingPlacements.TryGetValue(slot,out var pending)&&
            RegisteredController(slot,pending.Controller)!=null ? 2 : 0;
    }
    private void RemoveActor(int slot) {
        if(!_actors.Remove(slot,out var actor))return;
        _searchNavigation?.Forget(actor.Bot);
        // Never unlock a new pawn's weapon lock when a slot is reused.
        if(RegisteredController(slot,actor.Controller)?.PlayerPawn.Value is {IsValid:true} pawn&&
            pawn.Handle==actor.Pawn&&pawn.NumSpawns==actor.SpawnCount)_controller?.Unlock(slot,LockKind.Weapon);
    }
    private NativeIngressNavigation CreateIngressNavigation() => new(bot => ManagedPawn(bot, includeReleased:false),
        KnifePawn, bot => ManagedPawn(bot, includeReleased:true));

    private nint KnifePawn(nint bot) {
        nint scopedKnife=_meleeRushPawn?.Invoke(bot)??0;
        if(scopedKnife!=0)return scopedKnife;
        nint configuredKnife=_weapon=="knife" ? ManagedPawn(bot,includeReleased:true) : 0;
        if(configuredKnife==0)return 0;
        var activeWeapon=new CCSPlayerPawn(configuredKnife).WeaponServices?.ActiveWeapon?.Value;
        return activeWeapon is {IsValid:true}&&new CCSWeaponBase(activeWeapon.Handle).VData?.GearSlot==gear_slot_t.GEAR_SLOT_RIFLE
            ? 0 : configuredKnife;
    }

    private nint ManagedPawn(nint address,bool includeReleased) {
        if(!_active||address==0)return 0;
        var player=new CCSBot(address).Controller;
        if(player is not {IsValid:true,IsBot:true}||
            player.PlayerPawn.Value is not {IsValid:true,LifeState:0} pawn||pawn.Bot?.Handle!=address)return 0;
        var slot=player.Slot;var handle=player.EntityHandle.Raw;
        // Native AI can update the replacement before the bridge sees a
        // death event or tick. The previous life's handoff ends here.
        if(_actors.TryGetValue(slot,out var actor)&&actor.Controller==handle&&
            (includeReleased||_paused||!actor.Released||!SameLife(actor,pawn)))return pawn.Handle;
        return _pendingPlacements.TryGetValue(slot,out var pending)&&pending.Controller==handle ? pawn.Handle : 0;
    }
    private nint LivePlayerPawn() {
        var player=Utilities.GetPlayerFromSlot(_humanSlot);
        return player is {IsValid:true,IsBot:false}&&player.PlayerPawn.Value is {IsValid:true,LifeState:0} pawn
            ? pawn.Handle : 0;
    }
    private nint DirectPursuitTarget(int slot) => ReleasedActor(slot)!=null ? LivePlayerPawn() : 0;
    private void CheckActors() {
        if(!_active||_paused||_map!=Server.MapName)return;
        var now=Server.CurrentTime;
        bool planDue=now>=_nextCheck;
        if(planDue)_nextCheck=now+.125f;
        foreach(var (slot,actor) in _actors.ToArray()) {
            var player=RegisteredController(slot,actor.Controller);var pawn=player?.PlayerPawn.Value;
            if(player is null){RemoveActor(slot);continue;}
            if(pawn?.IsValid!=true||pawn.LifeState!=0) {
                if(actor.Pawn!=0)AwaitReplacement(slot,actor);
                continue;
            }
            if(actor.Pawn!=0&&!SameLife(actor,pawn)){AwaitReplacement(slot,actor);continue;}
            if(pawn.Bot is not { } bot||bot.Handle==0||pawn.AbsOrigin is not { } origin)continue;
            bool firstWeaponBind=actor.Pawn==0||actor.Bot==0;
            Vector3 position=new(origin.X,origin.Y,origin.Z);
            if(actor.Pawn==0&&!SearchReturn.Near(position,actor.PlacedPosition,32,32))continue;
            actor.Bot=bot.Handle;
            actor.Pawn=pawn.Handle;
            actor.SpawnCount=pawn.NumSpawns;
            // The native profile belongs to the controller, not the pawn. Read
            // after confirming this placed life; early registration may race it.
            if(firstWeaponBind||planDue)ReportBotProfile(actor,now);
            // Lock switches weapons immediately. Keep the existing lock while
            // it matches the selected slot, and bind a late pawn on placement.
            if(firstWeaponBind||planDue&&_controller is { } controller&&controller.GetWeaponLock(slot)!=WeaponLockTarget)
                ApplyWeapon(slot);
            if(_searchNavigation is not { } navigation)continue;
            SetSearchScope(actor);
            if(!actor.PlacementAcknowledged) {
                // The script switches back to walking as soon as it gets
                // this receipt. Retire the old life before opening that gate.
                if(pawn.MoveType==MoveType_t.MOVETYPE_NONE)
                    navigation.RetireUnassignedMovement(bot,observedEnemy:0);
                actor.PlacementAcknowledged=true;
                TrainingAiEvidence.Write(FormattableString.Invariant($"aim.ai.placed session={_session} epoch={_epoch} slot={slot} generation={actor.Generation} position={position:F1}"));
                ReplyActor(actor);
            }
            if(actor.Released||pawn.MoveType==MoveType_t.MOVETYPE_NONE||_controller?.IsLocked(slot,LockKind.All)!=false)
                continue;
            navigation.RetireUnassignedMovement(bot,observedEnemy:0);
            actor.Released=true;
            TrainingAiEvidence.Write(FormattableString.Invariant($"aim.ai.handoff session={_session} epoch={_epoch} slot={slot} generation={actor.Generation} trigger=direct_pursuit position={position:F1}"));
        }
    }

    private void Stop() {
        if(_active&&_searchNavigation is { } navigation)
            Logger.LogInformation("aim.ai.ingress session={Session} epoch={Epoch} goals={Goals} rejectedMoveTo={RejectedMoveTo} suppressedHunt={SuppressedHunt} handoffGoals={HandoffGoals}",
                _session,_epoch,navigation.IssuedGoals,navigation.RejectedMoves,navigation.SuppressedHunts,navigation.CompletedGoals);
        _active=false;_paused=false;
        foreach(var slot in _actors.Keys.ToArray())RemoveActor(slot);
        _pendingPlacements.Clear();
        _placementGenerations.Clear();
        foreach(var (name,setting) in _settings) {
            try {var cvar=ConVar.Find(name);if(cvar?.StringValue==setting.Applied)cvar.StringValue=setting.Before;}
            catch(Exception error){Logger.LogWarning(error,"aim.ai.setting restore_failed name={Name}",name);}
        }
        _settings.Clear();
        // CSS owns upstream hook lifetime. A mode swap never reloads patches.
    }
}
