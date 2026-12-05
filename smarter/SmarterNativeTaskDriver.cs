using System.Runtime.InteropServices;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Utils;
using CS2GGTrainingAim;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

// Smarter selects one task; CS2's MoveTo state computes and follows its path.
// Hunt and other native task producers cannot replace that goal while leased.
internal sealed class SmarterNativeTaskDriver : IDisposable
{
    private const int Fastest = 1;
    private const float ProgressDistance = 8;
    private const float ProgressTimeout = 1.5f;
    internal const string MoveToSignature =
        "F2 0F 10 02 F2 0F 11 81 E8 02 00 00 8B 42 08 48 8D 91 E0 02 00 00 89 81 F0 02 00 00 44 89 81 F4 02 00 00 E9 ? ? ? ?";
    internal const string HuntUpdateSignature =
        "48 89 4C 24 08 55 57 48 81 EC E8 00 00 00 48 8B 05 ? ? ? ? 48 8B FA 48 8B E9 F3 0F 10 40 30 F3 0F 5C 82 C8 05 00 00";
    // Windows server.dll SHA256 7e88b23196b0a746d99c7c622f947b96c25de61cc4d921d8dda79e515c4b48a8:
    // unique RVA 0x2c7dc0; profiling name CCSBot::ComputePath at +0x66.
    // rcx=bot, rdx=XYZ*, r8d=route, xmm3=float argument, stack+0x28=optional bool*.
    // The last two argument semantics are deliberately not inferred. Return
    // at RVA 0x2c8481 is movzx eax,dil (native one-byte bool).
    internal const string ComputePathSignature =
        "48 8B C4 48 89 58 18 48 89 70 20 55 57 41 54 41 55 41 56 48 8D A8 F8 FE FF FF 48 81 EC E0 01 00 00 44 0F 29 40 A8 45 8B E0";
    // Win64 AttackState::OnUpdate at RVA 0x331a28 adds 35.5 HU to the
    // enemy's current Z and passes a 100 HU argument to CCSBot::ComputePath.
    internal const string MeleeChaseComputeSignature =
        "F3 0F 58 25 ? ? ? ? F3 0F 58 C2 F3 0F 11 5D 8B F3 0F 10 1D ? ? ? ? F3 0F 11 65 8F F3 0F 11 45 87 E8 ? ? ? ?";
    private const float MeleeChaseHeight = 35.5f;
    private const float MeleeChaseRange = 100;
    // Same Windows image: unique RVA 0x2f2300, profiling name at +0x41.
    // rcx=bot, dl=bool, xmm2/xmm3=float; EAX=0 following, 1 endpoint,
    // 2 path failure. Native's own segment timeout clears its path and returns
    // 2 at 0x2f3620; MoveTo then switches to Idle at 0x33e3a9.
    internal const string UpdatePathMovementSignature =
        "48 8B C4 48 89 58 18 88 50 10 55 56 57 41 54 41 55 41 56 41 57 48 8D 6C 24 90 48 81 EC 70 01 00 00";

    internal sealed record Bindings(NativeMoveTo State, NativePathLayout Path,
        MemoryFunctionVoid<nint, nint, int> MoveTo,
        MemoryFunctionVoid<nint, nint> Hunt, MemoryFunctionVoid<nint, nint> Attack,
        MemoryFunctionWithReturn<nint, nint, int, float, nint, byte> ComputePath,
        MemoryFunctionWithReturn<nint, byte, float, float, int> UpdatePathMovement,
        Func<nint, float> RepathTimestamp, Action<nint> InvalidateRepath,
        Action<nint, nint, bool> PreserveEnemy, Action<nint> EnterIdle, bool CanNormalizeMeleeChase = false);

    private sealed class TaskGoal(Vector3 position)
    {
        public Vector3 Position { get; } = position;
        public bool? ComputeResult { get; set; }
        public Vector3? LastEndpoint { get; set; }
        public float? TimestampBeforeCompute { get; set; }
        public bool Deferred { get; set; }
        public int PathRevision { get; set; }
        public int? TerminalFollowResult { get; set; }
        public bool? SearchPathStaysInArea { get; set; }
        public RouteProgress? Progress { get; set; }
        public float ProgressTime { get; set; }
    }
    private readonly record struct RouteProgress(int Revision, int Segment, Vector3? Waypoint, bool Ladder,
        Vector3 Origin, float Distance);

    private readonly Func<nint, bool> _ownsMovement;
    private readonly Func<nint, nint, bool> _blocksAttack;
    private readonly Func<nint, nint, bool>? _tracksTarget;
    private readonly Func<nint, (Vector3 AirborneOrigin, float GroundZ)?>? _sameFloorMeleeTarget;
    private readonly Action<nint, Vector3, Vector3>? _onMeleeChaseNormalized;
    private readonly Bindings _native;
    private readonly Dictionary<nint, TaskGoal> _goals = [];
    private readonly Dictionary<nint, nint> _pendingAttacks = [];
    private readonly Dictionary<nint, Stack<(TaskGoal? Goal, int Revision)>> _pathUpdates = [];
    private readonly (BaseMemoryFunction Function, Func<DynamicHook, HookResult> Callback, HookMode Mode)[] _hooks;
    private readonly Vector _goal = new(0, 0, 0);
    private readonly Vector _meleeChaseGoal = new(0, 0, 0);
    private int _installed;
    private bool _disposed;

    public SmarterNativeTaskDriver(Func<nint, bool> ownsMovement, Func<nint, nint, bool> blocksAttack,
        Func<nint, (Vector3 AirborneOrigin, float GroundZ)?>? sameFloorMeleeTarget = null,
        Action<nint, Vector3, Vector3>? onMeleeChaseNormalized = null, Func<nint, nint, bool>? tracksTarget = null)
        : this(ownsMovement, blocksAttack, Resolve(sameFloorMeleeTarget is not null), sameFloorMeleeTarget, onMeleeChaseNormalized, tracksTarget) { }

    // Injectable native boundary permits the real hooks and memory reader to
    // be tested without pretending that a managed test runs the CS2 engine.
    internal SmarterNativeTaskDriver(Func<nint, bool> ownsMovement, Func<nint, nint, bool> blocksAttack, Bindings native,
        Func<nint, (Vector3 AirborneOrigin, float GroundZ)?>? sameFloorMeleeTarget = null,
        Action<nint, Vector3, Vector3>? onMeleeChaseNormalized = null, Func<nint, nint, bool>? tracksTarget = null)
    {
        _ownsMovement = ownsMovement; _blocksAttack = blocksAttack; _native = native;
        _sameFloorMeleeTarget = sameFloorMeleeTarget;
        _onMeleeChaseNormalized = onMeleeChaseNormalized;
        _tracksTarget = tracksTarget;
        _hooks = [
            (native.Hunt, OnHunt, HookMode.Pre),
            (native.MoveTo, OnMoveTo, HookMode.Pre),
            (native.Attack, OnAttack, HookMode.Pre),
            (native.ComputePath, OnComputePath, HookMode.Pre),
            (native.ComputePath, OnComputedPath, HookMode.Post),
            (native.UpdatePathMovement, OnUpdatePathMovement, HookMode.Pre),
            (native.UpdatePathMovement, OnUpdatedPathMovement, HookMode.Post),
        ];
        try
        {
            foreach (var (function, callback, mode) in _hooks)
            {
                if (function.Handle == 0)
                    throw new InvalidOperationException($"Smarter native task hook unavailable: {callback.Method.Name}");
                function.Hook(callback, mode); _installed++;
            }
        }
        catch { Dispose(); throw; }
    }

    private static Bindings Resolve(bool normalizeMeleeChase)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Smarter native tasks require Windows x64.");
        var state = NativeMoveTo.Resolve(NativeAPI.FindSignature(Addresses.ServerPath, MoveToSignature),
            NativeAPI.FindSignature(Addresses.ServerPath, NativeMoveTo.IdleSignature));
        var idle = new MemoryFunctionVoid<nint>(NativeMoveTo.IdleSignature);
        if (idle.Handle == 0) throw new InvalidOperationException("CCSBot::Idle binding unavailable.");
        var path = NativePathLayout.Resolve(Schema.GetSchemaOffset("CCSBot", "m_pathIndex"),
            NativeAPI.FindSignature(Addresses.ServerPath, NativePathLayout.ResetSignature),
            NativeAPI.FindSignature(Addresses.ServerPath, NativePathLayout.FollowSignature),
            NativeAPI.FindSignature(Addresses.ServerPath, NativePathLayout.ReadSegmentSignature));
        var meleeChase = normalizeMeleeChase ? NativeAPI.FindSignature(Addresses.ServerPath, MeleeChaseComputeSignature) : 0;
        bool supportedMeleeChase = meleeChase != 0 && MatchesMeleeChaseCallsite(meleeChase,
            NativeAPI.FindSignature(Addresses.ServerPath, ComputePathSignature));
        return new(state, path, new(MoveToSignature), new(HuntUpdateSignature), new(NativeAttackPerception.AttackSignature), new(ComputePathSignature),
            new(UpdatePathMovementSignature),
            bot => new CCSBot(bot).RepathTimer.Timestamp, InvalidateRepath, NativeAttackPerception.Bind(), bot => idle.Invoke(bot),
            supportedMeleeChase);
    }

    internal static bool MatchesMeleeChaseCallsite(nint instruction, nint computePath)
    {
        if (instruction == 0 || computePath == 0 || instruction + 40 + Marshal.ReadInt32(instruction + 36) != computePath)
            return false;
        nint height = instruction + 8 + Marshal.ReadInt32(instruction + 4);
        nint range = instruction + 25 + Marshal.ReadInt32(instruction + 21);
        return Marshal.ReadInt32(height) == BitConverter.SingleToInt32Bits(MeleeChaseHeight) &&
            Marshal.ReadInt32(range) == BitConverter.SingleToInt32Bits(MeleeChaseRange);
    }

    private static void InvalidateRepath(nint bot)
    {
        // CCSBot constructor 0x2bc343 calls CountdownTimer ctor 0xca8c80:
        // Duration=0, Timestamp=-1 (constant RVA 0x178ae30), Timescale=1.
        // Restore those public fields only when a new task needs a real path;
        // retain WorldGroupId and let ComputePath replace the old path itself.
        var timer = new CCSBot(bot).RepathTimer;
        timer.Duration = 0; timer.Timestamp = -1; timer.Timescale = 1;
    }

    private HookResult OnHunt(DynamicHook hook) => _ownsMovement(hook.GetParam<nint>(1))
        ? HookResult.Handled : HookResult.Continue;
    private HookResult OnMoveTo(DynamicHook hook) => _ownsMovement(hook.GetParam<nint>(0))
        ? HookResult.Handled : HookResult.Continue;
    private HookResult OnAttack(DynamicHook hook)
    {
        nint bot = hook.GetParam<nint>(0), enemy = hook.GetParam<nint>(1);
        if (_tracksTarget?.Invoke(bot, enemy) == false) return HookResult.Handled;
        if (!_blocksAttack(bot, enemy)) return HookResult.Continue;
        if (enemy != 0) _pendingAttacks[bot] = enemy;
        _native.PreserveEnemy(bot, enemy, false);
        return HookResult.Handled;
    }

    private HookResult OnComputePath(DynamicHook hook)
    {
        nint bot = hook.GetParam<nint>(0);
        if (!_ownsMovement(bot))
        {
            NormalizeMeleeChase(hook, bot);
            return HookResult.Continue;
        }
        if (TryGoal(bot, hook.GetParam<nint>(1), out var goal))
        {
            goal.TimestampBeforeCompute = _native.RepathTimestamp(bot);
            return HookResult.Continue;
        }
        // Hunt/Investigate can call ComputePath directly, bypassing MoveTo.
        // Do not substitute XYZ: those states also retain their own nav area.
        hook.SetReturn((byte)0);
        return HookResult.Handled;
    }

    private void NormalizeMeleeChase(DynamicHook hook, nint bot)
    {
        if (!_native.CanNormalizeMeleeChase || _sameFloorMeleeTarget is null || bot == 0 ||
            hook.GetParam<int>(2) != Fastest || hook.GetParam<float>(3) != MeleeChaseRange || hook.GetParam<nint>(4) != 0)
            return;
        nint position = hook.GetParam<nint>(1);
        if (position == 0 || _sameFloorMeleeTarget(bot) is not { } target || _native.Path.HasActiveLadder(bot)) return;

        Vector3 requested = Marshal.PtrToStructure<Vector3>(position);
        var airborneGoal = target.AirborneOrigin + Vector3.UnitZ * MeleeChaseHeight;
        if (requested != airborneGoal || !float.IsFinite(target.GroundZ) || target.GroundZ >= target.AirborneOrigin.Z)
            return;

        // Pass a separate vector so the original caller's stack and all
        // native path options remain untouched. Only navigation uses it.
        var normalized = new Vector3(requested.X, requested.Y, target.GroundZ + MeleeChaseHeight);
        _meleeChaseGoal.X = normalized.X;
        _meleeChaseGoal.Y = normalized.Y;
        _meleeChaseGoal.Z = normalized.Z;
        hook.SetParam(1, _meleeChaseGoal.Handle);
        _onMeleeChaseNormalized?.Invoke(bot, requested, normalized);
    }

    private HookResult OnComputedPath(DynamicHook hook)
    {
        nint bot = hook.GetParam<nint>(0);
        if (!_ownsMovement(bot) || !TryGoal(bot, hook.GetParam<nint>(1), out var goal))
            return HookResult.Continue;
        // MoveTo Enter computes its path BEFORE ChangeState stores CurrentState.
        // Requiring IsActiveGoal here loses the very first result after spawn.
        goal.ComputeResult = hook.GetReturn<byte>() != 0;
        // RVA 0x2c7e40 compares m_repathTimer (schema 0x4f08) with its
        // current time. An unelapsed timer returns false, sets optionalOut=1,
        // and leaves the old path intact. A real attempt advances Timestamp
        // by the engine's 0.4-0.6 second duration before destroying that path.
        nint optionalOut = hook.GetParam<nint>(4);
        goal.Deferred = goal.ComputeResult == false && (optionalOut != 0
            ? Marshal.ReadByte(optionalOut) != 0
            : goal.TimestampBeforeCompute is { } before && float.IsFinite(before) && _native.RepathTimestamp(bot) == before);
        if (!goal.Deferred) goal.SearchPathStaysInArea = null;
        if (goal.ComputeResult == true)
        {
            goal.PathRevision++;
            goal.TerminalFollowResult = null;
            goal.LastEndpoint = _native.Path.ActivePath(bot).Endpoint;
        }
        return HookResult.Continue;
    }

    private HookResult OnUpdatePathMovement(DynamicHook hook)
    {
        nint bot = hook.GetParam<nint>(0);
        // An ingress-owned call can be superseded before the engine runs it.
        // CounterStrikeSharp skips Post in that case, so do not open a frame.
        if (!_ownsMovement(bot)) return HookResult.Continue;
        if (!_pathUpdates.TryGetValue(bot, out var calls)) _pathUpdates[bot] = calls = new();
        calls.Push(_goals.TryGetValue(bot, out var assigned) &&
            OwnsGoal(new CCSBot(bot), assigned.Position) ? (assigned, assigned.PathRevision) : default);
        return HookResult.Continue;
    }

    private HookResult OnUpdatedPathMovement(DynamicHook hook)
    {
        nint bot = hook.GetParam<nint>(0);
        if (!_ownsMovement(bot) || !_pathUpdates.TryGetValue(bot, out var calls) || calls.Count == 0)
            return HookResult.Continue;
        var observed = calls.Pop();
        if (calls.Count == 0) _pathUpdates.Remove(bot);
        int result = hook.GetReturn<int>();
        if (observed.Goal is not null && result is 1 or 2 &&
            _goals.TryGetValue(bot, out var assigned) && ReferenceEquals(assigned, observed.Goal) &&
            assigned.PathRevision == observed.Revision &&
            OwnsGoal(new CCSBot(bot), assigned.Position) && !assigned.Deferred)
            assigned.TerminalFollowResult = result;
        return HookResult.Continue;
    }

    private bool TryGoal(nint bot, nint position, out TaskGoal goal)
    {
        if (position != 0 && _goals.TryGetValue(bot, out var assigned) &&
            Matches(assigned.Position, Marshal.PtrToStructure<Vector3>(position)))
        { goal = assigned; return true; }
        goal = null!; return false;
    }

    private static bool Matches(Vector3 left, Vector3 right) =>
        MathF.Abs(left.X - right.X) <= 0.5f && MathF.Abs(left.Y - right.Y) <= 0.5f && MathF.Abs(left.Z - right.Z) <= 0.5f;

    public bool OwnsGoal(CCSBot bot, Vector3 goal) => !_disposed && bot.Handle != 0 &&
        _goals.TryGetValue(bot.Handle, out var assigned) && assigned.Position == goal &&
        _native.State.IsActiveGoal(bot.Handle, goal.X, goal.Y, goal.Z, Fastest);

    public bool HasActiveLadder(CCSBot bot, Vector3 goal) =>
        OwnsGoal(bot, goal) && _native.Path.HasActiveLadder(bot.Handle);

    public (int Index, Vector3? Endpoint) InspectPath(CCSBot bot) =>
        _disposed || bot.Handle == 0 ? (-1, null) : _native.Path.ActivePath(bot.Handle);

    public bool EnsureMoveTo(CCSBot bot, Vector3 goal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (bot.Handle == 0 || !_ownsMovement(bot.Handle) || !float.IsFinite(goal.X) || !float.IsFinite(goal.Y) || !float.IsFinite(goal.Z))
            return false;
        if (OwnsGoal(bot, goal)) return false;
        bool changed = !_goals.TryGetValue(bot.Handle, out var assigned) || assigned.Position != goal;
        if (changed) assigned = new(goal);
        // A future repath timer makes native MoveTo keep the OLD path. A real
        // goal change must enter ComputePath's full branch immediately, not
        // briefly follow an old bombsite/combat route under the new task.
        _native.InvalidateRepath(bot.Handle);
        assigned!.ComputeResult = null;
        assigned.TerminalFollowResult = null;
        assigned.SearchPathStaysInArea = null;
        assigned.Deferred = false; assigned.TimestampBeforeCompute = null; assigned.LastEndpoint = null;
        assigned.Progress = null;
        _goals[bot.Handle] = assigned;
        _goal.X = goal.X; _goal.Y = goal.Y; _goal.Z = goal.Z;
        try { _native.MoveTo.Invoke(bot.Handle, _goal.Handle, Fastest, bypasshook: true); }
        catch { _goals.Remove(bot.Handle); throw; }
        return true;
    }

    public NativeTaskFeedback Observe(CCSBot bot, Vector3 goal, Vector3 position, float arrivalTolerance = 24,
        TrainingMovementArea? searchArea = null, float? arrivalHeightTolerance = null)
    {
        if (_disposed || bot.Handle == 0 || !_goals.TryGetValue(bot.Handle, out var assigned) || assigned.Position != goal)
            return NativeTaskFeedback.None;
        if (SearchReturn.Near(position, goal, arrivalTolerance, arrivalHeightTolerance ?? arrivalTolerance))
            return NativeTaskFeedback.Arrived;
        // Observe the native terminal result before its caller leaves MoveTo.
        // State loss alone can also be a foreign cancellation and is not proof
        // that this regional candidate was unreachable.
        // Endpoint completion can be a partial path. Only actual proximity to
        // the requested goal above proves arrival, even without point access.
        if (assigned.TerminalFollowResult is 1 or 2) return NativeTaskFeedback.Failed;
        // A throttled call did not test reachability. Native MoveTo may leave
        // for Idle; rebind that same goal instead of blacklisting every area.
        if (assigned.Deferred)
            return OwnsGoal(bot, goal) ? NativeTaskFeedback.Pending : NativeTaskFeedback.Interrupted;
        if (assigned.ComputeResult == false) return NativeTaskFeedback.Failed;
        if (!OwnsGoal(bot, goal))
            return assigned.LastEndpoint is { } endpoint && SearchReturn.Near(position, endpoint, 24, 24)
                ? NativeTaskFeedback.Failed : NativeTaskFeedback.Interrupted;
        var path = _native.Path.ActivePath(bot.Handle);
        if (path.Index >= 0)
        {
            // Only blind regional search is constrained. A visible chase or
            // a verified jump can legitimately use the other side of an edge.
            if (searchArea is not null && _native.Path.CanReadPoints && searchArea.Contains(position))
            {
                if (!assigned.SearchPathStaysInArea.HasValue &&
                    _native.Path.ReadRemainingPoints(bot.Handle) is { Count: > 0 } remaining)
                    assigned.SearchPathStaysInArea = searchArea.ContainsPath(position, remaining);
                if (assigned.SearchPathStaysInArea == false) return NativeTaskFeedback.Failed;
            }
            assigned.LastEndpoint = path.Endpoint;
            return ObserveProgress(bot.Handle, assigned, path.Index, position);
        }
        return assigned.ComputeResult.HasValue ? NativeTaskFeedback.Failed : NativeTaskFeedback.None;
    }

    private NativeTaskFeedback ObserveProgress(nint bot, TaskGoal assigned, int index, Vector3 position)
    {
        bool ladder = _native.Path.HasActiveLadder(bot);
        var active = ladder ? default : _native.Path.ActiveWaypoint(bot);
        Vector3? waypoint = active.Index == index ? active.Position : null;
        var previous = assigned.Progress.GetValueOrDefault();
        bool sameSegment = assigned.Progress.HasValue && previous.Segment == index &&
            previous.Waypoint == waypoint && previous.Ladder == ladder;
        var origin = sameSegment ? previous.Origin : position;
        // The current waypoint can lead away from the final goal around a
        // wall. On a ladder or without readable points, use the farthest
        // displacement from a fixed origin so oscillation earns credit once.
        float distance = waypoint is { } point ? Vector3.Distance(position, point) : -Vector3.Distance(position, origin);
        bool progressed = !assigned.Progress.HasValue ||
            previous.Revision == assigned.PathRevision && index > previous.Segment ||
            sameSegment && previous.Distance - distance >= ProgressDistance;
        if (progressed) assigned.ProgressTime = Server.CurrentTime;
        if (progressed || !sameSegment)
            assigned.Progress = new(assigned.PathRevision, index, waypoint, ladder, origin, distance);
        else if (previous.Revision != assigned.PathRevision)
            assigned.Progress = previous with { Revision = assigned.PathRevision };
        return Server.CurrentTime - assigned.ProgressTime >= ProgressTimeout ? NativeTaskFeedback.Failed : NativeTaskFeedback.Following;
    }

    public bool Retire(CCSBot bot)
    {
        if (_disposed || bot.Handle == 0 || !_goals.TryGetValue(bot.Handle, out var assigned)) return false;
        try
        {
            // The scope may already be withdrawn. Retiring its exact still-live
            // native task does not require permission to start another task,
            // and must never overwrite a foreign/combat state that replaced it.
            if (!OwnsGoal(bot, assigned.Position)) return false;
            var visible = NativeAttackPerception.VisibleTarget(bot);
            _native.EnterIdle(bot.Handle);
            if (visible != 0) _native.PreserveEnemy(bot.Handle, visible, true);
            // The next native task needs to compute its own route immediately.
            _native.InvalidateRepath(bot.Handle);
            return true;
        }
        finally { DiscardRoute(bot.Handle); }
    }

    public void ResumeAttack(CCSBot bot, nint visibleTarget = 0)
    {
        if (_disposed) return;
        var enemy = visibleTarget != 0 ? visibleTarget : _pendingAttacks.GetValueOrDefault(bot.Handle);
        if (enemy == 0 || _tracksTarget?.Invoke(bot.Handle, enemy) == false || _blocksAttack(bot.Handle, enemy)) return;
        _pendingAttacks.Remove(bot.Handle);
        if (!bot.IsAttacking && NativeAttackPerception.CanResume(bot, enemy))
            _native.Attack.Invoke(bot.Handle, enemy);
    }

    public void DiscardRoute(nint bot)
    {
        _goals.Remove(bot);
        _pathUpdates.Remove(bot);
    }
    public void Discard(nint bot)
    {
        DiscardRoute(bot);
        _pendingAttacks.Remove(bot);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            while (_installed > 0)
            {
                var (function, callback, mode) = _hooks[--_installed];
                function.Unhook(callback, mode);
            }
        }
        finally { _goals.Clear(); _pendingAttacks.Clear(); _pathUpdates.Clear(); }
    }
}
