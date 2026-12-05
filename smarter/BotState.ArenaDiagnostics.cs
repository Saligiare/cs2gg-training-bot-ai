using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CS2GGTrainingAim;
using Microsoft.Extensions.Logging;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

public partial class BotState
{
    private readonly ArenaChainEvidence _arenaEvidence = new();
    private readonly Dictionary<ArenaLifeKey,ArenaLogPublication> _arenaLogPublication = [];
    private static readonly ArenaPhysics NoArenaPressPhysics = new(0,0,0,0);
    private static readonly JsonSerializerOptions ArenaEvidenceJson = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, IncludeFields = true, WriteIndented = true };

    private static ArenaLifeKey EvidenceIdentity(int slot, ParkourPawn actor) =>
        new(slot,actor.Scope.Key,actor.Pawn.ToString("x",CultureInfo.InvariantCulture));

    private void ObserveArenaEvidence(int slot, ParkourPawn actor, NativeTaskFeedback feedback,
        Vector3 actualPosition, bool grounded)
    {
        // The caller has just read this pawn in OnTick. Never let a delayed old
        // actor callback activate another generation over the current one.
        if (!_parkourPawns.TryGetValue(slot,out var current) || !ReferenceEquals(current,actor) ||
            actor.Scope.Map != Server.MapName) return;
        var key = EvidenceIdentity(slot,actor);
        int tick = Server.TickCount;
        _arenaEvidence.Activate(key,actor.Scope.Map,tick,livePursuit:true);
        var jump = actor.State.Input.Current;
        var climbOutcome = actor.State.AttackHopFrame ? JumpOutcome.None : actor.State.LastOutcome;
        ArenaMotionEvidence? source = jump is { AttackOnly: false, Motion: { } motion, PresetId: { } id }
            ? new(id,motion.Source,motion.Ready,jump.Takeoff,jump.Landing,motion.Duration,
                motion.Evidence?.Source,motion.Evidence?.Duration,jump.Observations?.Count ?? 0) : null;
        var pawn = Utilities.GetPlayerFromSlot(slot)?.PlayerPawn.Value;
        bool matchingPawn = pawn?.IsValid == true && pawn.Handle == actor.Pawn;
        // Physics belongs to the actual press observation. Avoid three cvar
        // lookups and a weapon-data read for every bot on every idle tick.
        var physics = climbOutcome == JumpOutcome.Pressed ? new ArenaPhysics(
            ConVar.Find("sv_gravity")?.GetPrimitiveValue<float>() ?? 0,
            ConVar.Find("sv_jump_impulse")?.GetPrimitiveValue<float>() ?? 0,
            ConVar.Find("sv_airaccelerate")?.GetPrimitiveValue<float>() ?? 0,
            matchingPawn ? SmarterJumpRoutes.MaximumGroundSpeed(pawn!) : 0) : NoArenaPressPhysics;
        bool attacking = matchingPawn && pawn!.Bot is { } bot && bot.Handle == actor.Bot && bot.IsAttacking;
        _arenaEvidence.Observe(key,new(tick,actor.Phase.ToString(),feedback,climbOutcome,
            actualPosition,grounded,actor.Goal,attacking,source,physics,actor.State.PlanReason,actor.State.Input.NativePulseWritten));
        var publication = ArenaPublication(key);
        if (matchingPawn && pawn!.Bot is { } observedBot && observedBot.Handle == actor.Bot &&
            publication.ShouldTrace(tick, ((int)actor.Phase, (int)feedback, (int)actor.State.LastOutcome,
                grounded, observedBot.IsEnemyVisible, attacking), actor.Goal))
            TraceArenaMovement(slot, actor, pawn, observedBot, actualPosition, feedback, "task");
        bool validPosition = float.IsFinite(actualPosition.X) && float.IsFinite(actualPosition.Y) && float.IsFinite(actualPosition.Z);
        bool checkTransition = !validPosition || actor.Phase == ArenaPhase.Blocked ||
            feedback is NativeTaskFeedback.Failed or NativeTaskFeedback.Arrived ||
            climbOutcome is JumpOutcome.Pressed or JumpOutcome.Landed or JumpOutcome.Missed or
                JumpOutcome.Rejected or JumpOutcome.RunupUnavailable;
        if (publication.ShouldInspect(((int)actor.Phase,(int)feedback,(int)actor.State.LastOutcome,validPosition),
            checkTransition,actor.Phase == ArenaPhase.Combat && grounded && attacking))
        {
            var evidence = _arenaEvidence.Report(tick,[key],slot).Current.SingleOrDefault();
            var failure = actor.State.LastOutcome is JumpOutcome.Rejected or JumpOutcome.Missed
                ? actor.State.Input.ControlFailure : null;
            if (evidence is not null && publication.ShouldPublish(evidence.FullChainPass,evidence.Failures,failure?.Stage,failure?.Reason))
                PublishArenaEvidence(evidence,matchingPawn ? pawn : null,failure);
        }
    }

    private void ObserveArenaJumpEvent(CCSPlayerController? player)
    {
        if (player is not { IsValid: true, IsBot: true } ||
            !_parkourPawns.TryGetValue(player.Slot, out var actor) ||
            _searchScope?.Invoke(player.Slot) != actor.Encoded ||
            player.PlayerPawn.Value is not { IsValid: true, LifeState: 0, Bot: { } bot, AbsOrigin: { } at } pawn ||
            pawn.Handle != actor.Pawn || bot.Handle != actor.Bot) return;
        TraceArenaMovement(player.Slot, actor, pawn, bot, new(at.X, at.Y, at.Z), NativeTaskFeedback.None, "player_jump");
    }

    private void TraceArenaMovement(int slot, ParkourPawn actor, CCSPlayerPawn pawn, CCSBot bot,
        Vector3 position, NativeTaskFeedback feedback, string trigger)
    {
        var enemy = bot.Enemy.Value;
        Vector3? target = bot.IsEnemyVisible && enemy is { IsValid: true, LifeState: 0, AbsOrigin: { } at } &&
            enemy.Handle==actor.LockedHuman
            ? new(at.X, at.Y, at.Z) : null;
        var (index, endpoint) = _parkourNative?.InspectPath(bot) ?? (-1, null);
        var approach = actor.State.ApproachProgress;
        var input = actor.State.Input;
        var runupFailure = actor.State.LastOutcome == JumpOutcome.RunupUnavailable ? input.LastRunupFailure : null;
        var jump = input.Current ?? runupFailure?.Jump ?? actor.State.PlannedJump;
        var velocity = pawn.AbsVelocity;
        var weapon = pawn.WeaponServices?.ActiveWeapon?.Value?.DesignerName;
        var pulse = trigger=="player_jump" ? input.ReadPulseStatus(slot).ToString() : null;
        TrainingAiEvidence.Write(FormattableString.Invariant($"""
            aim.ai.motion_trace trigger={trigger} scope={actor.Scope.Key} slot={slot} pawn={actor.Pawn:x} tick={Server.TickCount}
            weapon={weapon} phase={actor.Phase} attacking={bot.IsAttacking} grounded={(pawn.Flags&1)!=0}
            position={position:F1} velocity=<{velocity.X:F1}, {velocity.Y:F1}, {velocity.Z:F1}>
            target={target:F1} targetGrounded={target.HasValue&&(enemy!.Flags&1)!=0} lastGround={actor.State.LastSeenTarget:F1}
            goal={actor.Goal:F1} native={feedback} nativeIndex={index} nativeEnd={endpoint:F1} plan={actor.State.PlanReason}
            approachWaypoint={approach.Index}/{approach.Count}
            pursuitTarget={actor.LivePursuitTarget:F1} pursuitCheckpoint={actor.PursuitCheckpoint}/{actor.PursuitRoute?.Corridor?.Count ?? 0}
            pursuitEnd={actor.PursuitDestination} pursuitEndpoint={actor.PursuitRoute?.Position:F1}
            jump={actor.State.LastOutcome} motion={jump?.PresetId} entry={jump?.Entry:F1} takeoff={jump?.Takeoff:F1} landing={jump?.Landing:F1}
            lease={input.Active} jumpQueued={input.LaunchCommitted} pulseWritten={input.NativePulseWritten} pulseAtEvent={pulse}
            runupFailure={runupFailure?.Stage} attackHop={actor.State.AttackHopFrame}
            """));
    }

    private void TraceGroundedMeleeGoal(nint address,Vector3 raw,Vector3 corrected)
    {
        if(ArenaOwner(address) is not { } actor||new CCSBot(address).Controller is not { } player||
            !ArenaPublication(EvidenceIdentity(player.Slot,actor)).ShouldTraceMeleeGoal(Server.TickCount))return;
        TrainingAiEvidence.Write(FormattableString.Invariant($"aim.ai.melee_goal scope={actor.Scope.Key} slot={player.Slot} tick={Server.TickCount} requested={raw:F1} grounded={corrected:F1}"));
    }

    private void EndArenaEvidence(int slot, ParkourPawn actor, string reason)
    {
        var key = EvidenceIdentity(slot,actor);
        _arenaEvidence.End(key,Server.TickCount,reason);
        _arenaLogPublication.Remove(key);
    }

    private void ObserveArenaAttackAction(CCSPlayerController shooter, bool meleeHit = false)
    {
        int slot = shooter.Slot;
        if (!shooter.IsValid || !shooter.IsBot || !_parkourPawns.TryGetValue(slot,out var actor) ||
            (_trainingMovementOwner?.Invoke(slot) ?? 0) != 0 ||
            (meleeHit ? actor.State.OwnsInput || actor.Goal.HasValue : HasArenaMovement(slot)) ||
            actor.Scope.Map != Server.MapName || _searchScope?.Invoke(slot) != actor.Encoded) return;
        var pawn = shooter.PlayerPawn.Value;
        if (pawn?.IsValid != true || pawn.LifeState != 0 || pawn.Handle != actor.Pawn ||
            (meleeHit && (pawn.Flags & 1) == 0)) return;
        var key = EvidenceIdentity(slot,actor);
        _arenaEvidence.RecordAttackAction(key,Server.TickCount,meleeHit);
        ArenaPublication(key).ArmAttack();
    }

    private void TraceArenaMeleeHit(CCSPlayerController attacker, CCSPlayerController victim)
    {
        if (!_parkourPawns.TryGetValue(attacker.Slot, out var actor) ||
            (_trainingMovementOwner?.Invoke(attacker.Slot) ?? 0) != 0 || actor.Scope.Map != Server.MapName ||
            _searchScope?.Invoke(attacker.Slot) != actor.Encoded ||
            attacker.PlayerPawn.Value is not { IsValid: true } pawn || pawn.Handle != actor.Pawn ||
            victim.PlayerPawn.Value?.Handle != actor.LockedHuman) return;
        TrainingAiEvidence.Write(FormattableString.Invariant(
            $"aim.ai.melee_hit scope={actor.Scope.Key} slot={attacker.Slot} tick={Server.TickCount} grounded={(pawn.Flags & 1) != 0} attackHop={actor.State.AttackHopFrame}"));
    }

    private ArenaLogPublication ArenaPublication(ArenaLifeKey key)
    {
        if (!_arenaLogPublication.TryGetValue(key,out var publication))
            _arenaLogPublication.Add(key,publication = new());
        return publication;
    }

    // This state is per scope+pawn. Ordinary ticks do not construct a report
    // or serialize JSON; an event/meaningful transition only arms one check.
    private sealed class ArenaLogPublication
    {
        private (int Phase,int Native,int Jump,bool ValidPosition)? _last;
        private (int Phase,int Native,int Jump,bool Grounded,bool Visible,bool Attacking)? _lastTrace;
        private Vector3? _lastTraceGoal;
        private int _lastTraceTick;
        private int? _lastMeleeGoalTick;
        private bool _attackPending, _publishedPass;
        private readonly HashSet<string> _publishedFailures = [];
        private readonly HashSet<(string Stage,string? Reason)> _publishedControlFailures = [];
        public void ArmAttack() => _attackPending = true;
        public bool ShouldTrace(int tick,(int Phase,int Native,int Jump,bool Grounded,bool Visible,bool Attacking) state,Vector3? goal=null)
        {
            if (_lastTrace.HasValue && tick >= _lastTraceTick &&
                tick-_lastTraceTick < (_lastTrace==state&&_lastTraceGoal==goal ? 192 : 16)) return false;
            _lastTrace=state;_lastTraceGoal=goal;_lastTraceTick=tick;
            return true;
        }
        public bool ShouldTraceMeleeGoal(int tick)
        {
            if(_lastMeleeGoalTick is { } last&&tick>=last&&tick-last<64)return false;
            _lastMeleeGoalTick=tick;
            return true;
        }
        public bool ShouldInspect((int Phase,int Native,int Jump,bool ValidPosition) observation,
            bool relevantTransition,bool groundedNativeCombat)
        {
            bool changed = _last != observation; _last = observation;
            bool action = _attackPending && groundedNativeCombat;
            if (action) _attackPending = false;
            return action || changed && relevantTransition;
        }
        public bool ShouldPublish(bool fullChainPass,IReadOnlyList<string> failures,string? controlStage = null,string? controlReason = null)
        {
            bool publish = fullChainPass && !_publishedPass;
            _publishedPass |= fullChainPass;
            foreach (string failure in failures) publish |= _publishedFailures.Add(failure);
            if (controlStage is not null) publish |= _publishedControlFailures.Add((controlStage,controlReason));
            return publish;
        }
    }

    private void PublishArenaEvidence(ArenaLifeEvidence evidence,CCSPlayerPawn? pawn,JumpControlFailure? controlFailure)
    {
        var livePhysics = new ArenaPhysics(
            ConVar.Find("sv_gravity")?.GetPrimitiveValue<float>() ?? 0,
            ConVar.Find("sv_jump_impulse")?.GetPrimitiveValue<float>() ?? 0,
            ConVar.Find("sv_airaccelerate")?.GetPrimitiveValue<float>() ?? 0,
            pawn is not null ? SmarterJumpRoutes.MaximumGroundSpeed(pawn) : 0);
        static string? Bound(string? value,int maximumJsonLength)
        {
            if (value is null || JsonSerializer.Serialize(value).Length <= maximumJsonLength) return value;
            return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();
        }
        string Summary(int scopeLimit,int motionLimit,int failureLimit) => JsonSerializer.Serialize(new
        {
            scope = Bound(evidence.Identity.ScopeGeneration,scopeLimit), pawn = evidence.Identity.Pawn,
            map = Bound(evidence.Map,48), status = evidence.Status, fullChainPass = evidence.FullChainPass,
            failures = evidence.Failures.TakeLast(failureLimit).Select(reason => Bound(reason,64)), failureCount = evidence.Failures.Count,
            milestones = evidence.Milestones, phase = evidence.Latest?.Phase, native = evidence.Latest?.NativeFeedback,
            jump = evidence.Latest?.JumpOutcome, motionId = Bound(evidence.Motion?.Id,motionLimit),
            inputRejection = controlFailure?.Stage, inputRejectionReason = Bound(controlFailure?.Reason,64),
            rejectedRoute = Bound(controlFailure?.Route.PresetId,motionLimit), livePhysics,
            loadedMvid = typeof(BotState).Assembly.ManifestModule.ModuleVersionId.ToString("D")
        });
        string json = Summary(128,96,6);
        if (json.Length > 1450) json = Summary(64,48,3);
        TrainingAiEvidence.Write($"aim.ai.chain_evidence {json}");
        Logger.LogInformation("aim.ai.chain_evidence {Evidence}",json);
    }

    private void RegisterArenaDiagnostics() => AddCommand("cs2gg_aim_task_report",
        "Read observed arena task/jump evidence as JSON. Server only; optional player slot.",OnArenaTaskReport);

    private void OnArenaTaskReport(CCSPlayerController? caller, CommandInfo command)
    {
        // Explicit guard also applies when the callback is invoked directly:
        // this report is exposed only to the local server/RCON operator.
        if (caller is not null)
        { command.ReplyToCommand("{\"schema\":1,\"error\":\"server_only\",\"fullChainPass\":false}"); return; }
        int? slot = null;
        if (command.ArgCount > 2 || command.ArgCount == 2 &&
            (!int.TryParse(command.GetArg(1),NumberStyles.None,CultureInfo.InvariantCulture,out int parsed) || parsed < 0))
        { command.ReplyToCommand("{\"schema\":1,\"error\":\"usage: cs2gg_aim_task_report [slot]\",\"fullChainPass\":false}"); return; }
        if (command.ArgCount == 2) slot = int.Parse(command.GetArg(1),CultureInfo.InvariantCulture);
        var active = _parkourPawns.Where(pair =>
        {
            var pawn = Utilities.GetPlayerFromSlot(pair.Key)?.PlayerPawn.Value;
            return pair.Value.Scope.Map == Server.MapName && pawn?.IsValid == true && pawn.LifeState == 0 &&
                pawn.Handle == pair.Value.Pawn && (_trainingMovementOwner?.Invoke(pair.Key) ?? 0) == 0 &&
                _searchScope?.Invoke(pair.Key) == pair.Value.Encoded;
        }).Select(pair => EvidenceIdentity(pair.Key,pair.Value)).ToArray();
        var report = _arenaEvidence.Report(Server.TickCount,active,slot);
        // Keep full detail for current lives. The bounded closed-life ledger is
        // summarized here so repeated respawns cannot produce megabytes of
        // historical state-change events in one console response.
        var compact = report with
        {
            Runtime = new(typeof(BotState).Assembly.ManifestModule.ModuleVersionId.ToString("D"),
                Environment.ProcessId,Server.MapName,ModuleVersion),
            RecentClosed = report.RecentClosed.TakeLast(slot.HasValue ? 32 : 16)
                .Select(life => life with { Events = [] }).ToArray()
        };
        // ReplyToCommand delegates to Server.PrintToConsole, which appends a
        // newline. Emit JSON lines separately instead of one very long native
        // console message; the concatenated RCON response is still one JSON.
        foreach (string line in JsonSerializer.Serialize(compact,ArenaEvidenceJson).Split('\n'))
            command.ReplyToCommand(line);
    }
}
