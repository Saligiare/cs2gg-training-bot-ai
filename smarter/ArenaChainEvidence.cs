using System.Numerics;
using CS2GGTrainingAim;

namespace BotState;

internal sealed record ArenaLifeKey(int Slot, string ScopeGeneration, string Pawn);
internal sealed record ArenaPhysics(float Gravity, float JumpImpulse, float AirAcceleration, float MaximumGroundSpeed);
internal sealed record ArenaMotionEvidence(string Id, string Source, bool Ready, Vector3 Takeoff, Vector3 Landing,
    float Duration, string? OriginalSource, float? OriginalDuration, int SourceObservationCount = 0,
    float LandingRadius = 24, float LandingHeight = 8);
internal sealed record ArenaChainObservation(int Tick, string Phase, NativeTaskFeedback NativeFeedback,
    JumpOutcome JumpOutcome, Vector3 Position, bool Grounded, Vector3? Goal, bool NativeAttacking,
    ArenaMotionEvidence? Motion, ArenaPhysics Physics, string? PlanReason = null, bool NativePulseWritten = false);
internal sealed record ArenaChainEvent(int Tick, string Phase, string NativeFeedback, string JumpOutcome,
    Vector3 Position, bool Grounded, Vector3? Goal, bool NativeAttacking, string? MotionId, string? PlanReason,
    bool NativePulseWritten);
internal sealed record ArenaLifeEvidence(ArenaLifeKey Identity, string Map, bool Current, int ActivatedTick, int? EndedTick,
    string? EndReason, string Status, bool FullChainPass, IReadOnlyDictionary<string,int> Milestones,
    IReadOnlyList<string> Missing, IReadOnlyList<string> Failures, ArenaMotionEvidence? Motion, ArenaPhysics? Physics,
    ArenaChainEvent? Latest, IReadOnlyList<ArenaChainEvent> Events, int DroppedEvents,
    IReadOnlyList<int> WeaponFireTicks, int WeaponFireCount, IReadOnlyList<int> MeleeHitTicks, int MeleeHitCount);
internal sealed record ArenaChainReport(int Schema, int CaptureTick, string EvidenceSource, string Status, bool FullChainPass,
    IReadOnlyList<ArenaLifeEvidence> Current, IReadOnlyList<ArenaLifeEvidence> RecentClosed,
    IReadOnlyList<ArenaLifeKey> MissingSources, int RejectedStaleObservations, ArenaRuntimeIdentity? Runtime = null);
internal sealed record ArenaRuntimeIdentity(string AssemblyMvid, int ProcessId, string Map, string PluginVersion);

// A ledger of observations, with no engine calls or movement side effects.
// Input acceptance is only one milestone: it never implies lift-off, landing,
// native combat, or success. Identity includes both task generation and pawn.
internal sealed class ArenaChainEvidence
{
    private static readonly string[] Required = ["scopeActivated", "searchFollowing", "searchArrived",
        "approachFollowing", "pressed", "pulseWritten", "airborne", "landed", "attackAction", "combat"];
    private static readonly string[] RequiredPursuit = ["scopeActivated", "pursuitFollowing",
        "approachFollowing", "pressed", "pulseWritten", "airborne", "landed", "attackAction", "combat"];
    private const int EventLimit = 64, ClosedLifeLimit = 128;
    private readonly Dictionary<int,Life> _current = [];
    private readonly Queue<ArenaLifeEvidence> _closed = [];
    private int _rejectedStale;

    private sealed class Life(ArenaLifeKey key, string map, int tick, bool livePursuit)
    {
        public ArenaLifeKey Key { get; } = key;
        public string Map { get; } = map;
        public int Started { get; } = tick;
        public bool LivePursuit { get; } = livePursuit;
        public Dictionary<string,int> Milestones { get; } = new() { ["scopeActivated"] = tick };
        public List<string> Failures { get; } = [];
        public Queue<ArenaChainEvent> Events { get; } = [];
        public int Dropped;
        public ArenaChainEvent? Latest;
        public ArenaMotionEvidence? Motion;
        public ArenaPhysics? Physics;
        public int? PressedTick;
        public Vector3? PressedPosition;
        public int? AirborneTick;
        public int? LandedTick;
        public int? AttackActionTick;
        public Queue<int> WeaponFireTicks { get; } = [];
        public int WeaponFireCount;
        public Queue<int> MeleeHitTicks { get; } = [];
        public int MeleeHitCount;
        public bool FinishedAttempt;
        public bool Passed;
        public int? Ended;
        public string? EndReason;
    }

    public void Activate(ArenaLifeKey key, string map, int tick, bool livePursuit = false)
    {
        if (_current.TryGetValue(key.Slot,out var previous))
        {
            if (previous.Key == key) return;
            End(previous.Key,tick,"scope-replaced");
        }
        _current[key.Slot] = new(key,map,tick,livePursuit);
    }

    public void Observe(ArenaLifeKey key, ArenaChainObservation observation)
    {
        if (!_current.TryGetValue(key.Slot,out var life) || life.Key != key || observation.Tick < life.Started ||
            life.Latest is { } last && observation.Tick < last.Tick)
        { _rejectedStale++; return; }
        var o = observation;
        var entry = new ArenaChainEvent(o.Tick,o.Phase,o.NativeFeedback.ToString(),o.JumpOutcome.ToString(),
            o.Position,o.Grounded,o.Goal,o.NativeAttacking,o.Motion?.Id ?? life.Motion?.Id,o.PlanReason,o.NativePulseWritten);
        bool changed = life.Latest is not { } prior || prior.Phase != entry.Phase || prior.NativeFeedback != entry.NativeFeedback ||
            prior.JumpOutcome != entry.JumpOutcome || prior.Grounded != entry.Grounded || prior.Goal != entry.Goal ||
            prior.NativeAttacking != entry.NativeAttacking || prior.MotionId != entry.MotionId || prior.PlanReason != entry.PlanReason ||
            prior.NativePulseWritten != entry.NativePulseWritten;
        life.Latest = entry;
        if (changed)
        {
            if (life.Events.Count == EventLimit) { life.Events.Dequeue(); life.Dropped++; }
            life.Events.Enqueue(entry);
        }
        void Fail(string reason) { if (!life.Failures.Contains(reason)) life.Failures.Add(reason); }
        bool After(string milestone) => life.Milestones.TryGetValue(milestone,out int at) && o.Tick >= at;
        void Mark(string milestone) => life.Milestones.TryAdd(milestone,o.Tick);
        bool finite = float.IsFinite(o.Position.X) && float.IsFinite(o.Position.Y) && float.IsFinite(o.Position.Z);
        if (!finite) { Fail("invalid_observed_position"); return; }
        if (o.NativeFeedback == NativeTaskFeedback.Failed) Fail("native_path_failed");
        if (o.Phase == "Blocked") Fail(life.LivePursuit ? "pursuit_target_unavailable" : "regional_task_blocked");
        if (o.Phase == "Pursuit" && o.NativeFeedback == NativeTaskFeedback.Following && o.Goal.HasValue)
            Mark("pursuitFollowing");
        if (o.Phase == "Search" && o.NativeFeedback == NativeTaskFeedback.Following && o.Goal.HasValue)
            Mark("searchFollowing");
        if (o.Phase == "Search" && o.NativeFeedback == NativeTaskFeedback.Arrived && After("searchFollowing"))
        {
            if (o.Goal is { } goal && SearchReturn.Near(o.Position,goal,24,24)) Mark("searchArrived");
            else Fail("search_arrival_without_matching_position");
        }
        bool movedTowardTarget=After(life.LivePursuit ? "pursuitFollowing" : "searchArrived");
        if (o.Phase == "Approach" && o.NativeFeedback == NativeTaskFeedback.Following &&
            o.Goal.HasValue && movedTowardTarget) Mark("approachFollowing");
        if (o.Phase == "Traverse" && o.Grounded && o.Motion is { Ready: true } &&
            o.JumpOutcome is JumpOutcome.None or JumpOutcome.Pressed && movedTowardTarget)
            Mark("runupStarted");

        if (o.JumpOutcome == JumpOutcome.Pressed && (!life.PressedTick.HasValue || life.FinishedAttempt))
        {
            life.PressedTick = o.Tick; life.PressedPosition = o.Position;
            life.AirborneTick = life.LandedTick = life.AttackActionTick = null; life.FinishedAttempt = false;
            life.Motion = o.Motion; life.Physics = o.Physics;
            if (!o.Grounded) Fail("press_without_grounded_observation");
            else if (o.Motion is not { Ready:true } motion || string.IsNullOrEmpty(motion.Id) || string.IsNullOrEmpty(motion.Source))
                Fail("press_without_supported_motion_source");
            else if (!float.IsFinite(o.Physics.Gravity) || o.Physics.Gravity <= 0 ||
                !float.IsFinite(o.Physics.JumpImpulse) || o.Physics.JumpImpulse <= 0 ||
                !float.IsFinite(o.Physics.MaximumGroundSpeed) || o.Physics.MaximumGroundSpeed <= 0)
                Fail("press_without_live_physics");
            else if (After("approachFollowing") || After("runupStarted")) Mark("pressed");
        }
        if (!life.FinishedAttempt && o.NativePulseWritten && After("pressed")) Mark("pulseWritten");
        if (!life.FinishedAttempt && life.PressedTick is { } pressed && o.Tick > pressed && o.NativePulseWritten && !o.Grounded &&
            life.PressedPosition is { } launch && o.Position.Z > launch.Z)
        { life.AirborneTick ??= o.Tick; if (After("pulseWritten")) Mark("airborne"); }
        if (o.JumpOutcome is JumpOutcome.Missed or JumpOutcome.Rejected or JumpOutcome.RunupUnavailable)
        { Fail("jump_" + o.JumpOutcome.ToString().ToLowerInvariant()); life.FinishedAttempt = true; }
        if (o.JumpOutcome == JumpOutcome.Landed && !life.FinishedAttempt)
        {
            life.FinishedAttempt = true;
            if (!life.PressedTick.HasValue || !life.AirborneTick.HasValue) Fail("landing_without_observed_airborne");
            else if (!o.Grounded || life.Motion is not { } motion ||
                !SearchReturn.Near(o.Position,motion.Landing,motion.LandingRadius,motion.LandingHeight))
                Fail("landing_without_matching_grounded_position");
            else if (o.Tick <= life.AirborneTick.Value) Fail("landing_before_airborne_observation");
            else { life.LandedTick = o.Tick; if (After("airborne")) Mark("landed"); }
        }
        if (o.Phase == "Combat" && o.Grounded && o.NativeAttacking && life.LandedTick is { } landed && o.Tick > landed &&
            life.AttackActionTick is { } action && action > landed && o.Tick >= action && After("attackAction"))
        {
            Mark("combat");
            if (life.Failures.Count == 0) life.Passed = true;
        }
    }

    // Actual weapon fire or grounded melee damage, after scope ownership and
    // live pawn validation. Native IsAttacking alone can mean pursuit.
    public void RecordAttackAction(ArenaLifeKey key, int tick, bool meleeHit = false)
    {
        if (!_current.TryGetValue(key.Slot,out var life) || life.Key != key || tick < life.Started ||
            life.Latest is { } latest && tick < latest.Tick)
        { _rejectedStale++; return; }
        var ticks = meleeHit ? life.MeleeHitTicks : life.WeaponFireTicks;
        if (ticks.Count == 8) ticks.Dequeue();
        ticks.Enqueue(tick);
        if (meleeHit) life.MeleeHitCount++;
        else life.WeaponFireCount++;
        if (life.LandedTick is { } landed && tick > landed && life.Milestones.ContainsKey("landed"))
        {
            life.AttackActionTick = tick;
            life.Milestones.TryAdd("attackAction",tick);
        }
    }

    public void End(ArenaLifeKey key, int tick, string reason)
    {
        if (!_current.TryGetValue(key.Slot,out var life) || life.Key != key) return;
        life.Ended = tick; life.EndReason = reason; _current.Remove(key.Slot);
        if (_closed.Count == ClosedLifeLimit) _closed.Dequeue();
        _closed.Enqueue(Snapshot(life,false));
    }

    public ArenaChainReport Report(int tick, IReadOnlyCollection<ArenaLifeKey> currentPawns, int? slot = null)
    {
        var expected = currentPawns.Where(key => slot is null || key.Slot == slot).ToHashSet();
        var current = _current.Values.Where(life => expected.Contains(life.Key)).OrderBy(life => life.Key.Slot)
            .Select(life => Snapshot(life,true)).ToArray();
        var missing = expected.Where(key => !current.Any(life => life.Identity == key)).OrderBy(key => key.Slot).ToArray();
        bool pass = current.Length > 0 && missing.Length == 0 && current.All(life => life.FullChainPass);
        string status = expected.Count == 0 ? "no_active_scoped_pawns" : missing.Length > 0 ? "no_observations" :
            current.Any(life => life.Status == "failed") ? "failed" : pass ? "observed_pass" : "pending";
        return new(1,tick,"cs2_server_observations",status,pass,current,
            _closed.Where(life => slot is null || life.Identity.Slot == slot).ToArray(),missing,_rejectedStale);
    }

    private static ArenaLifeEvidence Snapshot(Life life, bool current)
    {
        var required = life.LivePursuit ? RequiredPursuit : Required;
        var missing = required.Where(stage => !life.Milestones.ContainsKey(stage) &&
            (stage != "approachFollowing" || !life.Milestones.ContainsKey("runupStarted"))).ToArray();
        bool pass = life.Passed && missing.Length == 0;
        string status = pass ? "observed_pass" : life.Failures.Count > 0 ? "failed" : current ? "pending" : "ended_incomplete";
        return new(life.Key,life.Map,current,life.Started,life.Ended,life.EndReason,status,pass,
            new Dictionary<string,int>(life.Milestones),missing,life.Failures.ToArray(),life.Motion,life.Physics,
            life.Latest,life.Events.ToArray(),life.Dropped,life.WeaponFireTicks.ToArray(),life.WeaponFireCount,
            life.MeleeHitTicks.ToArray(),life.MeleeHitCount);
    }
}
