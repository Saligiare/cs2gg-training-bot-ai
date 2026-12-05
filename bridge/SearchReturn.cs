using System.Numerics;

namespace CS2GGTrainingAim;

internal sealed class SearchReturn
{
    private const float RouteStallSeconds = 3;
    private PlatformJump? _approach;
    private Vector3? _approachWaypoint;
    private Vector3 _issuedFrom;
    private Vector3 _progressOrigin;
    private float _progressAt;
    private int _progressSegment;
    private bool _followedRoute;
    private bool _retriedStall;
    private bool _holding;
    private bool _reclaimedOwnership;
    public bool EnteredEncounter { get; private set; }
    public Vector3 SelectEncounterTarget(Vector3 position, Vector3 spawn, Vector3 player,
        bool seesPlayer, Vector3 livePlayer)
    {
        // A fresh bot enters through the saved encounter anchor. Visible
        // ground-level contact takes priority; an unreachable high player
        // cannot prevent fresh bots from approaching the encounter on foot.
        if (Near(position, spawn, 40, 24) || seesPlayer && MathF.Abs(position.Z - livePlayer.Z) <= 24)
            EnteredEncounter = true;
        return EnteredEncounter ? player : spawn;
    }
    public NavigationPlan PlanEncounterApproach(Vector3 position, Vector3 spawn, Vector3 player,
        bool seesPlayer, Vector3 livePlayer, Func<Vector3, NavigationPlan> jumpPlanner, out Vector3 target)
    {
        target = SelectEncounterTarget(position, spawn, player, seesPlayer, livePlayer);
        ObserveRoutingTarget(target);
        return position.Z <= target.Z - 24 ? jumpPlanner(target) : NavigationPlan.NativeGroundGoal(target);
    }
    private Vector3? _routingTarget;
    private readonly List<Vector3> _rejectedGoals = [];
    private (NavigationStatus Status, string? Reason)? _lastPlan;
    public bool ObservePlan(NavigationPlan plan)
    {
        var current = (plan.Status, plan.Reason);
        if (_lastPlan == current) return false;
        _lastPlan = current;
        return true;
    }
    public void ObserveRoutingTarget(Vector3 target)
    {
        if (_routingTarget is not { } previous || !Near(previous, target, 48, 24))
        { _rejectedGoals.Clear(); _routingTarget = target; }
    }
    public bool AllowsGoal(Vector3 point) => !_rejectedGoals.Any(goal => Near(goal, point, 12, 16));
    public void RejectAssignedGoal()
    {
        if (AssignedGoal is not { } goal) return;
        if (AllowsGoal(goal)) _rejectedGoals.Add(goal);
        if (_groundSearch is { } search && search.Points.TryPeek(out var next) && Near(goal, next, 12, 16))
            search.Points.Dequeue();
    }
    private float _issuedAt;
    private (PlatformJump Jump, Vector3 Point)? _runup;
    private (Vector3 Player, Queue<Vector3> Points)? _groundSearch;

    public bool Outside { get; private set; }
    public PlatformJump? AssignedApproach => _approach;
    public Vector3? AssignedGoal { get; private set; }
    public bool RouteFailed { get; private set; }

    public Vector3? RunupFor(PlatformJump jump) =>
        _runup is { } runup && ReferenceEquals(runup.Jump, jump) ? runup.Point : null;

    public void SetRunup(PlatformJump jump, Vector3 point) => _runup = (jump, point);

    public bool GroundSearchFor(Vector3 player, out Vector3? point)
    {
        point = null;
        if (_groundSearch is not { } search || !Near(search.Player, player, 48, 24)) return false;
        if (search.Points.TryPeek(out var next)) point = next;
        return true;
    }

    public void SetGroundSearch(Vector3 player, IEnumerable<Vector3> points) => _groundSearch = (player, new(points));

    public void AdvanceGroundSearch()
    {
        if (_groundSearch is { } search) search.Points.TryDequeue(out _);
    }

    // Arrival is a successful search step; it must advance just like a failed step.
    public bool AdvanceGroundSearchIfReached(Vector3 player, Vector3 position)
    {
        if (!GroundSearchFor(player, out var point) || point is not { } goal || !Near(position, goal, 24, 16)) return false;
        AdvanceGroundSearch();
        AssignedGoal = null;
        RouteFailed = false;
        return true;
    }

    public void SetOutside(bool outside) => Outside = outside;

    public static bool CanFight(bool knife, bool seesPlayer, bool outside, Vector3 position, Vector3 player) =>
        seesPlayer && (knife ? Near(position, player, 72, 24) : !outside);

    public Vector3? Hold(float now, Vector3 position)
    {
        if (_holding && AssignedGoal.HasValue) return null;
        _holding = true;
        return Issue(position, position, now);
    }

    public Vector3? Update(
        float now, Vector3 position, Vector3 player, PlatformJump? approach,
        bool fighting, bool grounded, bool pending, int segment, bool ownsRoute = true, Vector3? runup = null, Vector3? waypoint = null)
    {
        if (fighting)
        {
            AssignedGoal = null;
            RouteFailed = false;
            return null;
        }
        if (!grounded) return null;
        bool approachingJump = approach is not null;
        bool changedPurpose = _holding || !ReferenceEquals(approach, _approach) ||
            approachingJump && (waypoint ?? runup) != _approachWaypoint;
        _holding = false;
        var target = waypoint ?? runup ?? approach?.Entry ?? approach?.Takeoff ?? player;
        if (pending && !changedPurpose)
        {
            if (now - _issuedAt < RouteStallSeconds) return null;
            if (AssignedGoal is { } pendingGoal && Near(target, pendingGoal, 12, 16))
            {
                RouteFailed = true;
                return null;
            }
        }
        _approach = approach;
        _approachWaypoint = waypoint ?? runup;
        float arrivalRadius = approachingJump ? 12 : 24;
        if (AssignedGoal is not { } assigned)
        {
            _retriedStall = false;
            return Near(position, target, arrivalRadius, 16) ? null : Issue(target, position, now);
        }

        // Losing the native MoveTo state is not a failed path query, including
        // a takeover before the first path segment appeared. Reclaim the goal
        // instead of blacklisting it and stopping at the spawn.
        if (ownsRoute) _reclaimedOwnership = false;
        if (!Near(target, assigned, 12, 16)) _reclaimedOwnership = false;
        if (!ownsRoute && !Near(position, target, arrivalRadius, 16))
        {
            if (_reclaimedOwnership) return null;
            var reclaimed = Issue(target, position, now);
            _reclaimedOwnership = true;
            return reclaimed;
        }

        // Follow a moving player with a stable route. Tighten the target when
        // the previous path has ended, including right at the old destination.
        bool atPreviousGoal = Near(position, assigned, arrivalRadius, 16);
        float retargetRadius = segment >= 0 && !atPreviousGoal ? 48 : 12;
        if (changedPurpose || !Near(target, assigned, retargetRadius, 16))
        {
            _retriedStall = false;
            RouteFailed = false;
            if (!Near(position, target, arrivalRadius, 16) || changedPurpose)
                return Issue(target, position, now);
            return null;
        }

        if (segment >= 0)
        {
            _followedRoute = true;
            bool moved = Vector3.DistanceSquared(position, _progressOrigin) >= 24 * 24;
            if (moved) _retriedStall = false;
            if (segment != _progressSegment || moved)
            {
                _progressSegment = segment;
                _progressOrigin = position;
                _progressAt = now;
            }
            if (now - _progressAt < RouteStallSeconds)
            {
                RouteFailed = false;
                return null;
            }
        }

        // Leaving MoveTo for another engine state is different from a failed
        // path query. Reclaim a route that was actually being followed, even
        // if the transition happened before the bot had moved 64 units.
        if (!ownsRoute && _followedRoute && !Near(position, assigned, 36, 24))
            return Issue(assigned, position, now);

        if (segment >= 0 && !_retriedStall && !Near(position, assigned, arrivalRadius, 16))
        {
            _retriedStall = true;
            return Issue(assigned, position, now);
        }

        // A completed or unavailable route must not be cleared and recreated
        // each tick. Replan only after displacement from the last origin.
        if (segment >= 0 || Near(position, assigned, arrivalRadius, 16) ||
            Vector3.DistanceSquared(position, _issuedFrom) < 64 * 64)
        {
            RouteFailed = now - _issuedAt >= .5f &&
                !Near(position, assigned, arrivalRadius, 16);
            return null;
        }
        return Issue(assigned, position, now);
    }

    private Vector3 Issue(Vector3 target, Vector3 origin, float now)
    {
        AssignedGoal = target;
        RouteFailed = false;
        _issuedAt = now;
        _issuedFrom = _progressOrigin = origin;
        _progressAt = now;
        _progressSegment = -1;
        _followedRoute = false;
        return target;
    }

    internal static bool Near(Vector3 position, Vector3 target, float radius, float height)
    {
        Vector3 delta = position - target;
        return MathF.Abs(delta.Z) <= height && delta.X * delta.X + delta.Y * delta.Y <= radius * radius;
    }
}

internal sealed record PlatformJump(Vector3 Takeoff, Vector3 Landing, Vector2 LaunchVelocity, Vector3? Entry = null,
    string? PresetId = null, IReadOnlyList<Vector3>? Flight = null, int Priority = 0, bool EstimateMotion = false,
    IReadOnlyList<JumpControlFrame>? Controls = null, JumpMotionContract? Motion = null,
    IReadOnlyList<JumpObservation>? Observations = null, bool AttackOnly = false)
{
    public bool Executable => Motion?.Ready != false;
    public float FlightDeadline => Motion is { Ready: true } motion
        ? motion.Duration + motion.ClockUncertainty + 2f / 64 : 1;
    public bool FlightHullDucked(int endIndex) => Motion is { Frames: var poses } &&
        Flight is { } flight && poses.Count == flight.Count && endIndex > 0 && endIndex < poses.Count &&
        poses[endIndex - 1].Duck && poses[endIndex].Duck;

    public JumpControlFrame? ControlAt(float elapsed)
    {
        if (Controls is not { Count: > 0 } frames) return null;
        var selected = frames[0];
        foreach (var frame in frames)
        {
            if (frame.Time > elapsed) break;
            selected = frame;
        }
        return selected;
    }
    public static PlatformJump? CreateAttackHop(Vector3 position, float impulse, float gravity)
    {
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z)) return null;
        return new PlatformJump(position, position, Vector2.Zero, AttackOnly: true).WithBallisticMotion(impulse, gravity);
    }

    public PlatformJump? WithBallisticMotion(float impulse, float gravity, float maximumSpeed = 250)
    {
        if (!Executable) return null;
        float rise = Landing.Z - Takeoff.Z;
        // Ducking in the air raises the feet origin by half the standing /
        // crouched hull-height difference (72 - 54). The recorded Mirage
        // samples also contain this 9-unit change on their first crouched tick.
        float duckLift = AttackOnly ? 0 : 9;
        float discriminant = impulse * impulse - 2 * gravity * (rise - duckLift);
        if (!float.IsFinite(impulse) || !float.IsFinite(gravity) || impulse <= 0 || gravity <= 0 ||
            !float.IsFinite(discriminant) || discriminant <= 0) return null;
        float duration = (impulse + MathF.Sqrt(discriminant)) / gravity;
        if (!float.IsFinite(duration) || duration <= 0 || AttackOnly && duration > 1) return null;
        var velocity = XY(Landing - Takeoff) / duration;
        if (!float.IsFinite(maximumSpeed) || maximumSpeed <= 0 || velocity.Length() > maximumSpeed) return null;
        var frames = new JumpFlightFrame[17];
        var flight = new Vector3[17];
        for (int i = 0; i < flight.Length; i++)
        {
            float t = duration * i / (flight.Length - 1);
            float lift = t >= 2f / 64 ? duckLift : 0;
            flight[i] = Takeoff + new Vector3(velocity * t, impulse * t - gravity * t * t / 2 + lift);
            frames[i] = new(t, flight[i], lift > 0);
        }
        var source = AttackOnly ? "standing-attack-hop" : "estimated-single-hop";
        return this with { LaunchVelocity = velocity, Flight = flight, EstimateMotion = false, Controls = null,
            Motion = new(source, true, null, duration, gravity, impulse, frames, 1f / 64, Motion) };
    }
    public bool NeedsRunup => LaunchVelocity.LengthSquared() >= (Motion is { Ready: true } ? 1 : 30 * 30);

    public Vector2 LaunchDirection => NeedsRunup ? Vector2.Normalize(LaunchVelocity) : Unit(XY(Landing - Takeoff));

    public bool WithinRunup(Vector3 position) => SearchReturn.Near(position, Takeoff, 88, 14);

    public bool WithinPresetLanding(Vector3 position) => SearchReturn.Near(position, Landing, 24, 8);

    public bool ReachedLanding(Vector3 position) => AttackOnly ? SearchReturn.Near(position, Landing, 12, 8) : PresetId is not null
        ? WithinPresetLanding(position) : SearchReturn.Near(position, Landing, 56, 20);

    public bool CanApproach(Vector3 position)
    {
        float rise = Landing.Z - Takeoff.Z;
        if (rise <= 0) return MathF.Abs(position.Z - Takeoff.Z) <= 14;
        return position.Z <= Takeoff.Z + 24 && position.Z <= Landing.Z -
            (PresetId is null ? 24 : Math.Clamp(rise * .65f, 8, 24));
    }

    public bool CanStart(Vector3 position, bool grounded) =>
        grounded && CanApproach(position) && SearchReturn.Near(position, Takeoff, 28, 14);

    public bool AtRunupEntry(Vector3 position)
    {
        if (!NeedsRunup || !WithinRunup(position)) return false;
        var offset = XY(position - Takeoff);
        float along = Vector2.Dot(offset, LaunchDirection);
        return along <= -MinimumRunupDistance && (offset - along * LaunchDirection).LengthSquared() <= 12 * 12;
    }

    public float MinimumRunupDistance => Math.Clamp(LaunchVelocity.Length() * .16f, 12, 32);

    public float RunupProgress(Vector3 position) => Vector2.Dot(XY(position - Takeoff), LaunchDirection);

    public bool ReadyToJump(Vector3 position, Vector2 velocity)
    {
        if (!SearchReturn.Near(position, Takeoff, 10, 10)) return false;
        // Explicit motion has an actual momentum contract, even for a slow
        // horizontal hop or a standing vertical jump. The old observation-only
        // links keep their legacy tolerance until they have such a contract.
        if (Motion is { Ready: true } &&
            Vector2.Distance(velocity, LaunchVelocity) > MathF.Max(1, LaunchVelocity.Length() * .15f)) return false;
        if (!NeedsRunup) return true;
        return RunupProgress(position) is >= -8 and <= 6 &&
            Vector2.Distance(velocity, LaunchVelocity) <= LaunchVelocity.Length() * .15f;
    }

    public bool CanCheckEstimatedLaunch(Vector3 position, Vector2 velocity)
    {
        if (!NeedsRunup || Motion is not { Source: "estimated-single-hop" } motion ||
            !SearchReturn.Near(position, Takeoff, 10, 10) ||
            RunupProgress(position) is < -8 or > 6 ||
            Vector2.Dot(velocity, LaunchDirection) < LaunchVelocity.Length() * .65f) return false;
        var projected = Landing + (position - Takeoff) + new Vector3((velocity - LaunchVelocity) * motion.Duration, 0);
        return ReachedLanding(projected);
    }

    public bool CanCheckProjectedLaunch(Vector3 position, Vector2 velocity) =>
        CanCheckEstimatedLaunch(position, velocity) || CanCheckRecordedLaunch(position, velocity);

    public bool CanCheckRecordedLaunch(Vector3 position, Vector2 velocity)
    {
        if (!NeedsRunup || AttackOnly || Controls is not { Count: > 0 } ||
            Motion is not { Ready: true, Frames.Count: > 1 } motion ||
            !SearchReturn.Near(position, Takeoff, 10, 10) || RunupProgress(position) is < -8 or > 6 ||
            Vector2.Dot(velocity, LaunchDirection) < LaunchVelocity.Length() * .65f) return false;
        var last = motion.Frames[^1];
        var projected = last.Position + (position - Takeoff) + new Vector3((velocity - LaunchVelocity) * last.Time, 0);
        return ReachedLanding(projected);
    }

    public Vector2 Steering(Vector3 position, float yaw, bool launched, Vector3? flightTarget = null)
    {
        var approach = XY(Takeoff - position);
        float alignDistance = NeedsRunup ? 12 : 8;
        var direction = launched ? Unit(XY((flightTarget ?? Landing) - position)) :
            approach.LengthSquared() > alignDistance * alignDistance ? Unit(approach) : LaunchDirection;
        return CommandAxes(direction, yaw);
    }

    public Vector2 RunupVelocity(Vector3 position, float yaw)
    {
        // Near an estimated launch, steer toward the supported landing from
        // the actual approach line. Keeping the nominal heading here carries
        // any parallel offset into the deck edge.
        if (Motion is { Source: "estimated-single-hop" } motion && SearchReturn.Near(position, Takeoff, 12, 10))
            return CommandAxes(XY(Landing - position) / motion.Duration, yaw);
        // Track the launch axis with bounded lateral correction. Aiming
        // directly at the takeoff from beside the runway cuts across it.
        var direction = LaunchDirection;
        float progress = RunupProgress(position);
        var lateral = XY(Takeoff - position) + progress * direction;
        float speed = LaunchVelocity.Length();
        float limit = speed * (progress < -12 ? .5f : .12f);
        float correction = MathF.Min(limit, lateral.Length() * 6);
        return CommandAxes(LaunchVelocity + Unit(lateral) * correction, yaw);
    }

    internal static Vector2 CommandAxes(Vector2 world, float yaw)
    {
        float radians = yaw * MathF.PI / 180;
        var forward = new Vector2(MathF.Cos(radians), MathF.Sin(radians));
        return new(Vector2.Dot(world, forward), Vector2.Dot(world, new Vector2(-forward.Y, forward.X)));
    }

    private static Vector2 XY(Vector3 value) => new(value.X, value.Y);

    private static Vector2 Unit(Vector2 value) => value.LengthSquared() > 1 ? Vector2.Normalize(value) : Vector2.Zero;
}

// Observations remain evidence even when a clip cannot be executed. Unknown
// ground/stance fields stay unknown; author key masks retain their source encoding.
internal sealed record JumpObservation(int Tick, Vector3 Position, Vector3? Velocity,
    bool? Grounded, bool? Duck, ulong Buttons, float? Yaw);
internal sealed record JumpFlightFrame(float Time, Vector3 Position, bool Duck);
internal sealed record JumpMotionContract(string Source, bool Ready, string? RejectionReason,
    float Duration, float Gravity, float Impulse, IReadOnlyList<JumpFlightFrame> Frames,
    float ClockUncertainty = 1f / 64, JumpMotionContract? Evidence = null, float AirAcceleration = 12)
{
    // A source clip is not portable across physics settings. Estimates are
    // rebuilt using live values; recorded clips require the validated settings.
    public bool IsCompatible(float gravity, float impulse, float airAcceleration = 12) => Ready &&
        float.IsFinite(gravity) && float.IsFinite(impulse) &&
        MathF.Abs(gravity - Gravity) <= .001f && MathF.Abs(impulse - Impulse) <= .001f &&
        (Source != "demo-recorded-input" || float.IsFinite(airAcceleration) && MathF.Abs(airAcceleration - AirAcceleration) <= .001f);
}

// World-space input preserves the author's movement even when native aiming
// left the training bot looking in a different direction at the handoff.
internal sealed record JumpControlFrame(float Time, Vector2 WorldMove, bool Duck, ulong Modifiers = 0)
{
    public Vector2 RelativeTo(float yaw) => PlatformJump.CommandAxes(WorldMove, yaw);
}

// Sample the player each tick so a single airborne frame doesn't replace
// the grounded destination or the observed takeoff point.
internal sealed class GroundedPursuitTarget(PlatformJumpMap? map = null, TrainingMovementArea? searchArea = null)
{
    private const int HistoryLimit = 8;
    private readonly List<Vector3> _groundHistory = [];
    private readonly List<PlatformJump> _links = [];
    private readonly List<PlatformJump> _route = [];
    private PlatformJump[] _matchingPresets = [];
    private readonly HashSet<PlatformJump> _plannedLinks = new(ReferenceEqualityComparer.Instance);
    private Vector3? _plannedFor;
    private Vector3? _matchedAt;
    private Vector3? _takeoff;
    private Vector2 _groundVelocity;
    private Vector2 _launchVelocity;
    private bool _jumped;
    public Vector3? Position { get; private set; }
    public PlatformJump? Jump { get; private set; }


    public NavigationPlan PlanFor(Vector3 position, PlatformJumpInput input, Func<PlatformJump, bool>? usable = null,
        Func<Vector3, Vector3, bool>? walkable = null, Func<Vector3, bool>? allowedGoal = null, Vector3? destination = null)
    {
        // The authored area bounds the PLAYER. Bot spawns and valid approach
        // routes can be outside it; goals still come from the tracked player.
        bool Lane(Vector3 a, Vector3 b) => (allowedGoal is null || allowedGoal(b)) &&
            (walkable is null || walkable(a,b));
        bool Usable(PlatformJump jump) => usable is null || usable(jump);
        if (map?.Navigation is { } navigation && (destination ?? Position) is { } target)
        {
            var plan = navigation.FindPlan(position, target, input, Usable, walkable, allowedGoal: allowedGoal);
            if (plan.Jump is { } planned) { _plannedFor ??= target; _plannedLinks.Add(planned); }
            if (plan.Status != NavigationStatus.NoRoute) return plan;
            // Demonstrated jumps may be absent from the static mesh.
            var observed = destination.HasValue && destination != Position ? null : NextLinkFrom(position);
            if (observed is { PresetId: null } && input.ShouldApproach(observed, position) && Usable(observed) &&
                Lane(position, observed.Entry ?? observed.Takeoff))
                return new(NavigationStatus.Jump, [observed.Entry ?? observed.Takeoff], observed);
            return plan;
        }
        var link = destination.HasValue && destination != Position ? null : NextLinkFrom(position);
        var presets = destination.HasValue ? map?.AtLanding(destination.Value) ?? [] : _matchingPresets;
        if (link is not { PresetId: null } || !input.ShouldApproach(link, position))
            link = presets.FirstOrDefault(preset => input.ShouldApproach(preset, position) && Usable(preset));
        if (link is not null && Usable(link) && Lane(position, link.Entry ?? link.Takeoff))
            return new(NavigationStatus.Jump, [link.Entry ?? link.Takeoff], link);
        return (destination ?? Position) is { } player && walkable is not null && Lane(position, player)
            ? new(NavigationStatus.Walk, [player]) : NavigationPlan.Unavailable("no_validated_route");
    }

    public PlatformJump? ApproachFor(Vector3 position, PlatformJumpInput input, Func<PlatformJump, bool>? usable = null,
        Func<Vector3, Vector3, bool>? walkable = null) => PlanFor(position, input, usable, walkable).Jump;

    public NavigationPlan GroundPlan(Vector3 bot, Vector3 point, Func<Vector3, Vector3, bool> walkable,
        Func<Vector3, bool>? allowedGoal = null)
    {
        if (map?.Navigation is { } navigation)
            return navigation.FindPlan(bot, point, new(), _ => false, walkable, allowedGoal: allowedGoal);
        return (allowedGoal is null || allowedGoal(point)) && walkable(bot, point)
            ? new(NavigationStatus.Walk, [point]) : NavigationPlan.Unavailable("ground_disconnected");
    }

    public bool IsActiveLink(PlatformJump link) => link.PresetId is null
        ? _route.Any(active => ReferenceEquals(active, link))
        : _matchingPresets.Any(active => active.PresetId == link.PresetId) ||
            _plannedLinks.Any(active => active.PresetId == link.PresetId);

    public Vector3? ReturnPointFor(Vector3 position, Func<PlatformJump, bool>? usable = null)
    {
        var link = NextLinkFrom(position);
        if (link is not { PresetId: null })
            link = _matchingPresets.FirstOrDefault(preset => preset.CanApproach(position) &&
                (usable is null || usable(preset)));
        return link?.Entry ?? link?.Takeoff;
    }

    public IEnumerable<Vector3> NearbyCheckpoints(Vector3 bot, Vector3 player) =>
        (map?.NearbyCheckpoints(bot, player) ?? [])
            .Concat(map?.Navigation?.NearbyGroundPoints(bot, player, searchArea) ?? []);

    public bool CanWalkTo(Vector3 bot, Vector3 point) =>
        map?.Navigation is { } navigation ? navigation.CanWalk(bot, point) : MathF.Abs(bot.Z - point.Z) <= 18;

    private PlatformJump? NextLinkFrom(Vector3 position) => _route.FirstOrDefault(jump => jump.CanApproach(position));

    public void SuspendObservation(Vector3 position)
    {
        _takeoff = null;
        _jumped = false;
        _groundVelocity = Vector2.Zero;
        _groundHistory.Clear();
        _matchingPresets = [];
        _matchedAt = null;
        _plannedLinks.Clear();
        _plannedFor = null;
        if (Jump is { } jump && !(jump.PresetId is not null
            ? jump.WithinPresetLanding(position) : SearchReturn.Near(position, jump.Landing, 192, 32)))
            SelectRoute(null);
    }

    public bool Observe(Vector3 position, bool grounded, Vector3 velocity)
    {
        if (!grounded)
        {
            if (!_jumped && velocity.Z > 100)
            {
                _launchVelocity = new(velocity.X, velocity.Y);
                if (_launchVelocity.LengthSquared() < 1) _launchVelocity = _groundVelocity;
                _jumped = true;
            }
            return false;
        }
        if (_matchedAt != position)
        {
            if (_plannedFor is { } plannedFor && !SearchReturn.Near(position, plannedFor, 48, 12))
            {
                _plannedLinks.Clear();
                _plannedFor = null;
            }
            _matchingPresets = map?.AtLanding(position) ?? [];
            _matchedAt = position;
        }
        bool observed = false;
        if (_jumped && _takeoff is { } takeoff && position.Z - takeoff.Z is >= 24 and <= 96 &&
            SearchReturn.Near(position, takeoff, 192, 96))
        {
            var link = new PlatformJump(takeoff, position, _launchVelocity);
            link = link with { Entry = FindEntry(link) };
            _links.RemoveAll(old => SearchReturn.Near(old.Takeoff, takeoff, 16, 8) &&
                SearchReturn.Near(old.Landing, position, 24, 8));
            if (_links.Count == HistoryLimit) _links.RemoveAt(0);
            _links.Add(link);
            SelectRoute(link);
            observed = true;
        }
        else
        {
            var preset = _matchingPresets.FirstOrDefault();
            if (!KeepsRoute(position, preset))
            {
                var nearby = preset ?? _links.LastOrDefault(link => SearchReturn.Near(position, link.Landing, 96, 16));
                if (!ReferenceEquals(Jump, nearby)) SelectRoute(nearby);
            }
        }

        Position = position;
        if (_takeoff is not { } previous || !SearchReturn.Near(position, previous, 32, 12))
            _groundHistory.Clear();
        if (_groundHistory.Count == 0 || !SearchReturn.Near(position, _groundHistory[^1], 16, 8))
        {
            if (_groundHistory.Count == HistoryLimit) _groundHistory.RemoveAt(0);
            _groundHistory.Add(position);
        }
        _groundVelocity = new(velocity.X, velocity.Y);
        _takeoff = position;
        _jumped = false;
        return observed;
    }

    private bool KeepsRoute(Vector3 position, PlatformJump? preset)
    {
        if (Jump is not { } current) return false;
        if (current.PresetId is not null) return ReferenceEquals(current, preset);
        return preset is not null ? current.WithinPresetLanding(position) :
            SearchReturn.Near(position, current.Landing, 192, 24);
    }

    private Vector3? FindEntry(PlatformJump jump)
    {
        foreach (var point in _groundHistory)
        {
            if (jump.AtRunupEntry(point)) return point;
        }
        return null;
    }

    private void SelectRoute(PlatformJump? goal)
    {
        Jump = goal;
        _route.Clear();
        for (var link = goal; link is not null;)
        {
            _route.Add(link);
            if (link.PresetId is not null) break;
            var takeoff = link.Takeoff;
            link = _links.LastOrDefault(previous => previous.Takeoff.Z < takeoff.Z - 12 &&
                SearchReturn.Near(previous.Landing, takeoff, 160, 20));
        }
        _route.Reverse();
    }
}
