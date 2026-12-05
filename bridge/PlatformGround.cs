using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace CS2GGTrainingAim;

internal static class PlatformGround
{
    internal const float PlayerHullRadius = 16;
    private static readonly Vector FeetClearance = new(-16, -16, 2);
    private static readonly Vector StandingTop = new(16, 16, 72);
    private static readonly Vector DuckingTop = new(16, 16, 54);
    private static readonly TraceOptions World = new() { InteractsWith = Masks.PlayerSolidBrushOnly };
    // The SDK's PlayerSolid includes the physics layers that block players;
    // TraceHullShape's ignoreEntity argument excludes only this pawn.
    private static readonly TraceOptions Players = new() { InteractsWith = Masks.PlayerSolid };
    private static readonly float[] Angles = [0, .7854f, -.7854f, 1.5708f, -1.5708f, MathF.PI];
    private static readonly float[] PlatformApproachRadii = [48, 40, 56, 64, 112];

    public static bool CanUsePreset(CCSPlayerPawn pawn, PlatformJump jump) => HasPresetClearance(pawn, jump, Players);

    internal static bool CanPlanPreset(CCSPlayerPawn pawn, PlatformJump jump, PlanningTraces traces) =>
        HasPresetClearance(pawn, jump, World, traces);

    internal static bool HasRoomBesideTarget(PlatformJump jump, Vector3 target)
    {
        // An open endpoint can still be reached by crossing the target's
        // hull on ascent. Reject that estimated arc before running to it.
        const float separation = 2 * PlayerHullRadius;
        var landing = jump.Landing - target;
        if (MathF.Abs(landing.Z) <= 24 && MathF.Abs(landing.X) < separation + 8 &&
            MathF.Abs(landing.Y) < separation + 8) return false;
        if (jump.Flight is not { Count: > 1 } flight) return true;
        for (int i = 1; i < flight.Count; i++)
        {
            var from = flight[i - 1] - target;
            var delta = flight[i] - flight[i - 1];
            float top = jump.FlightHullDucked(i) ? DuckingTop.Z : StandingTop.Z;
            // Expand the target by the moving bot's hull, plus one command
            // of horizontal drift. The exact live trace still gates launch.
            const float width = separation + 4;
            float enter = 0, leave = 1;
            if (Overlaps(from.X, delta.X, -width, width, ref enter, ref leave) &&
                Overlaps(from.Y, delta.Y, -width, width, ref enter, ref leave) &&
                Overlaps(from.Z, delta.Z, -top, StandingTop.Z - FeetClearance.Z, ref enter, ref leave))
                return false;
        }
        return true;

        static bool Overlaps(float from, float delta, float min, float max, ref float enter, ref float leave)
        {
            if (MathF.Abs(delta) < .0001f) return from >= min && from <= max;
            float a = (min - from) / delta, b = (max - from) / delta;
            enter = MathF.Max(enter, MathF.Min(a, b));
            leave = MathF.Min(leave, MathF.Max(a, b));
            return enter <= leave;
        }
    }

    private static bool HasPresetClearance(CCSPlayerPawn pawn, PlatformJump jump, TraceOptions options, PlanningTraces? traces = null)
    {
        if (!jump.Executable || jump.EstimateMotion) return false;
        if (jump.Entry is { } entry && !HasRunup(pawn, entry, jump, traces)) return false;
        if (SupportedPoint(pawn, jump.Takeoff, 10, traces) is not { } takeoff ||
            SupportedPoint(pawn, jump.Landing, 8, traces) is not { } landing)
            return false;
        bool landingDuck = jump.Motion is { Frames.Count: > 0 } motion && motion.Frames[^1].Duck;
        var occupied = Sweep(pawn, landing, landing, landingDuck, options, traces);
        if (occupied.Hit || occupied.AllSolid) return false;
        if (jump.Flight is not { Count: > 1 } flight) return true;
        var startOffset = takeoff - flight[0];
        var endOffset = landing - flight[^1];
        var previous = takeoff;
        for (int i = 1; i < flight.Count; i++)
        {
            var point = flight[i] + Vector3.Lerp(startOffset, endOffset, i / (float)(flight.Count - 1));
            // A recorded crouch later in the flight cannot make the standing
            // takeoff fit under a low ceiling. Use the larger hull across a
            // stance transition, and the crouched hull only for a fully
            // crouched segment. Legacy observations stay conservative.
            bool duck = jump.FlightHullDucked(i);
            var trace = Sweep(pawn, previous, point, duck, options, traces);
            if (trace.Hit || trace.AllSolid) return false;
            previous = point;
        }
        return true;
    }

    // The launch gate checks the observed launch state, not just the nominal
    // clip. For coasting estimates this projects the actual horizontal
    // momentum; recorded clips retain their observed path plus the launch
    // error. A nominally clear arc is insufficient if today's launch misses
    // the supporting surface or clips a wall with the actual hull.
    public static bool CanLaunch(CCSPlayerPawn pawn, PlatformJump jump, Vector3 position, Vector2 velocity) =>
        InspectLaunch(pawn, jump, position, velocity) == JumpLaunchStatus.Ready;

    public static JumpLaunchStatus InspectLaunch(CCSPlayerPawn pawn, PlatformJump jump, Vector3 position, Vector2 velocity)
    {
        if (!jump.Executable || jump.EstimateMotion) return JumpLaunchStatus.Unsupported;
        if (jump.Motion is not { Ready: true } motion)
        {
            if (!HasPresetClearance(pawn, jump, World)) return JumpLaunchStatus.Unsupported;
            return HasPresetClearance(pawn, jump, Players) ? JumpLaunchStatus.Ready : JumpLaunchStatus.Obstructed;
        }
        if (motion.Frames.Count < 2) return JumpLaunchStatus.Unsupported;
        bool verifyRecordedLanding = jump.Controls is { Count: > 0 } && !jump.ReadyToJump(position, velocity);
        var offset = position - jump.Takeoff;
        var drift = velocity - jump.LaunchVelocity;
        var previous = position;
        // Test brush geometry first so a dynamic body never turns an invalid
        // ballistic landing into a transient obstruction that retries forever.
        foreach (var options in new[] { World, Players })
        {
            previous = position;
            for (int i = 1; i < motion.Frames.Count; i++)
            {
                var frame = motion.Frames[i];
                var point = frame.Position + offset + new Vector3(drift * frame.Time, 0);
                var trace = Trace.TraceHullShape(Engine(previous), Engine(point), FeetClearance,
                    motion.Frames[i - 1].Duck && frame.Duck ? DuckingTop : StandingTop, pawn, options);
                if (trace.DidHit() || trace.IsAllSolid)
                    return ReferenceEquals(options, World) ? JumpLaunchStatus.Unsupported : JumpLaunchStatus.Obstructed;
                previous = point;
            }
            if (ReferenceEquals(options, World))
            {
                if (SupportedPoint(pawn, previous, 8) is not { } support) return JumpLaunchStatus.Unsupported;
                // A replay can tolerate different launch momentum only if
                // the projected support is connected to the intended deck.
                if (verifyRecordedLanding && (!jump.ReachedLanding(support) || !HasGroundLane(pawn, support, jump.Landing)))
                    return JumpLaunchStatus.Unsupported;
                if (motion.Source == "estimated-single-hop")
                {
                    // A live descent can cross the deck before the nominal
                    // sample. The landing must already have support one
                    // command earlier, not first touch a lip at the endpoint.
                    var early = previous - new Vector3(velocity * motion.ClockUncertainty, 0);
                    if (!jump.ReachedLanding(support) || SupportedPoint(pawn, early, 8) is not { } earlySupport ||
                        !jump.ReachedLanding(earlySupport)) return JumpLaunchStatus.Unsupported;
                }
            }
        }
        return JumpLaunchStatus.Ready;
    }

    public static Vector3? SupportedPoint(CCSPlayerPawn pawn, Vector3 point, float height, PlanningTraces? traces = null) =>
        FindFloor(pawn, point, traces) is { } floor && MathF.Abs(floor.Z - point.Z) <= height ? floor : null;

    public static bool HasRunup(CCSPlayerPawn pawn, Vector3 from, PlatformJump jump, PlanningTraces? traces = null)
    {
        if (!jump.WithinRunup(from)) return false;
        return HasGroundLane(pawn, from, jump.Takeoff, traces);
    }

    public static bool HasGroundLane(CCSPlayerPawn pawn, Vector3 from, Vector3 to, PlanningTraces? traces = null)
    {
        if (SupportedPoint(pawn, from, 12, traces) is not { } a || SupportedPoint(pawn, to, 12, traces) is not { } b)
            return false;
        from = a;
        to = b;
        if (Sweep(pawn, from, to, false, World, traces).Hit)
            return false;

        // A clear hull can cross open air even when the endpoints nearly
        // overlap horizontally. Include the rise when spacing floor checks.
        int samples = (int)MathF.Ceiling(Vector3.Distance(from, to) / 16);
        for (int i = 1; i < samples; i++)
        {
            var point = Vector3.Lerp(from, to, (float)i / samples);
            var floor = Sweep(pawn, point + Vector3.UnitZ * 12, point - Vector3.UnitZ * 12,
                false, World, traces, ray: true);
            if (!floor.Hit || floor.AllSolid || floor.Up < .65f) return false;
        }
        return true;
    }

    public static Vector3? FindRunup(CCSPlayerPawn pawn, Vector3 position, PlatformJump jump)
    {
        var behind = -jump.LaunchDirection;
        if (behind.LengthSquared() < 1) behind = XY(position - jump.Takeoff);
        IEnumerable<Vector3> points = jump.NeedsRunup
            ? new[] { 72f, 56f, 40f, jump.MinimumRunupDistance + 1 }
                .Select(distance => jump.Takeoff + new Vector3(behind * distance, 0))
            : PointsAround(jump.Takeoff, behind, 56);
        foreach (var point in points)
        {
            if (FindFloor(pawn, point) is { } floor && HasRunup(pawn, floor, jump) &&
                (!jump.NeedsRunup || jump.AtRunupEntry(floor)) &&
                !SearchReturn.Near(position, floor, 20, 16))
                return floor;
        }
        return null;
    }

    public static IEnumerable<Vector3> FindBelow(CCSPlayerPawn pawn, Vector3 position, Vector3 player,
        PlanningTraces? traces = null)
    {
        var center = new Vector3(player.X, player.Y, position.Z);
        var towardBot = XY(position - center);
        foreach (float radius in PlatformApproachRadii)
        foreach (var point in PointsAround(center, towardBot, radius))
        {
            if (FindFloor(pawn, point, traces) is { } floor && floor.Z <= player.Z - ParkourNavigation.NativeStepHeight)
                yield return floor;
        }
    }

    private static Vector3? FindFloor(CCSPlayerPawn pawn, Vector3 point, PlanningTraces? traces = null)
    {
        var trace = Sweep(pawn, point + Vector3.UnitZ * 20, point - Vector3.UnitZ * 28, false, World, traces);
        return trace.Hit && !trace.AllSolid && trace.Up >= .65f ? trace.End + Vector3.UnitZ * 2 : null;
    }

    internal readonly record struct SweepResult(bool Hit, bool AllSolid, float Up, Vector3 End);
    internal readonly record struct SweepKey(Vector3 From, Vector3 To, bool Duck, bool Ray);

    private static SweepResult Sweep(CCSPlayerPawn pawn, Vector3 from, Vector3 to, bool duck, TraceOptions options,
        PlanningTraces? traces, bool ray = false)
    {
        var key = new SweepKey(from, to, duck, ray);
        if (traces is not null && traces.TryReuse(key, out var cached)) return cached;
        traces?.Reserve();
        var result = ray ? Trace.TraceEndShape(Engine(from), Engine(to), pawn, options) :
            Trace.TraceHullShape(Engine(from), Engine(to), FeetClearance, duck ? DuckingTop : StandingTop, pawn, options);
        var sample = new SweepResult(result.DidHit(), result.IsAllSolid, result.Normal.Z,
            new(result.EndPos.X, result.EndPos.Y, result.EndPos.Z));
        traces?.Remember(key, sample);
        return sample;
    }

    // Shared by the arena planner. Only brush queries are cached. The actual
    // launch still sweeps current world geometry and player hulls directly.
    internal sealed class PlanningTraces
    {
        private const int PerTick = 96, LifetimeTicks = 128, Capacity = 16384;
        private readonly Dictionary<SweepKey, (int Tick, SweepResult Result)> _cache = [];
        private int _tick = int.MinValue, _remaining;

        public void Begin(int tick)
        {
            if (_tick == tick) return;
            _tick = tick;
            _remaining = PerTick;
            if (_cache.Count >= Capacity) _cache.Clear();
        }

        public bool TryReuse(SweepKey key, out SweepResult result)
        {
            if (_cache.TryGetValue(key, out var item) && _tick - item.Tick < LifetimeTicks)
            { result = item.Result; return true; }
            result = default;
            return false;
        }

        public void Reserve()
        {
            if (_remaining == 0) throw PlanningDeferred.Instance;
            _remaining--;
        }

        public void Remember(SweepKey key, SweepResult result) => _cache[key] = (_tick, result);
    }

    internal sealed class PlanningDeferred : Exception
    {
        internal static readonly PlanningDeferred Instance = new();
    }

    private static IEnumerable<Vector3> PointsAround(Vector3 center, Vector2 direction, float radius)
    {
        float heading = direction.LengthSquared() < 1 ? 0 : MathF.Atan2(direction.Y, direction.X);
        foreach (float angle in Angles)
            yield return center + new Vector3(MathF.Cos(heading + angle) * radius, MathF.Sin(heading + angle) * radius, 0);
    }

    private static Vector Engine(Vector3 point) => new(point.X, point.Y, point.Z);
    private static Vector2 XY(Vector3 point) => new(point.X, point.Y);
}
