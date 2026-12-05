using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Modules.Cvars;
using CS2GGTrainingAim;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;

namespace BotState;

// Geometry-only provider. It cannot select an enemy or move a bot.
internal sealed class SmarterJumpRoutes(PlatformJumpMap map)
{
    private readonly record struct Physics(float Impulse, float Gravity, float Speed, float AirAcceleration);
    private readonly record struct Request(Vector3 Start, Vector3 Target, int LastTick,
        bool GroundChecked = false, NavigationPlan? GroundRoute = null, float? InitialYaw = null);
    private static readonly NavigationPlan Waiting = new(NavigationStatus.Pending, [], Reason: "planning_queue");
    private static readonly NavigationPlan Pending = new(NavigationStatus.Pending, [], Reason: "planning_budget");
    private readonly Dictionary<(PlatformJump Jump, Physics Physics, Vector3? Target), PlatformJump?> _resolved = [];
    private readonly PlatformGround.PlanningTraces _traces = new();
    private readonly SmarterGroundLaneCache _lanes = new(lifetimeTicks: 128);
    private readonly Dictionary<nint, Request> _requests = [];
    private readonly Queue<nint> _waiters = new();
    private readonly HashSet<nint> _queued = [];
    private int _lastPlanTick = int.MinValue, _resolutionWindow = int.MinValue, _candidateChecks;

    public NavigationPlan Plan(CCSPlayerPawn pawn, Vector3 position, Vector3 perceivedEnemy, PlatformJumpInput input,
        Func<Vector3, bool?>? canStrikeFrom = null, float? initialYaw = null,
        Action<NavigationIngressGoal>? onKnifeApproach = null)
    {
        if (map.Navigation is not { } navigation) return NavigationPlan.Unavailable("no_map_routes");
        int tick = Server.TickCount;
        nint id = pawn.Handle;
        while (_waiters.TryPeek(out var oldest) &&
            (!_requests.TryGetValue(oldest, out var request) || tick - request.LastTick > 2))
        { _waiters.Dequeue(); _queued.Remove(oldest); _requests.Remove(oldest); }

        if (!_requests.TryGetValue(id, out var active) || !SearchReturn.Near(active.Start, position, 48, 24) ||
            !SearchReturn.Near(active.Target, perceivedEnemy, 32, 16))
            active = new(position, perceivedEnemy, tick, InitialYaw: initialYaw);
        _requests[id] = active with { LastTick = tick };
        if (_queued.Add(id)) _waiters.Enqueue(id);
        if (_lastPlanTick == tick || _waiters.Peek() != id) return Waiting;
        _waiters.Dequeue(); _queued.Remove(id); _lastPlanTick = tick;
        bool Lane(Vector3 from, Vector3 to) => _lanes.Query(tick, from, to,
            () => PlatformGround.HasGroundLane(pawn, from, to, _traces));
        if (!active.GroundChecked)
        {
            // Retain the native corridor as a fallback while the combined graph
            // compares its distance with the available traversal links.
            var start = active.Start;
            bool CanWalkEntry(Vector3 point) => CanEnterGroundRoute(pawn, start, point, tick);
            var ground = navigation.FindShortestGroundRoute(start, active.Target, CanWalkEntry);
            bool walkTail = false, strikeApproach = false;
            if (ground is null)
            {
                _traces.Begin(tick);
                try
                {
                    ground = navigation.FindGroundRouteBesideTarget(start, active.Target, Lane, CanWalkEntry);
                    walkTail = ground.HasValue;
                    if (ground is null && canStrikeFrom is not null)
                    {
                        // A short, supported advance at the foot of a ledge can
                        // already put the player in range. Keep that precise move.
                        if (SearchReturn.Near(start, active.Target, 80, 72) &&
                            FindPlatformBase(pawn, active, Lane) is { } close &&
                            SearchReturn.Near(start, close, 64, ParkourNavigation.NativeStepHeight) &&
                            (canStrikeFrom(close) ?? throw PlatformGround.PlanningDeferred.Instance))
                        {
                            _requests.Remove(id);
                            return new(NavigationStatus.LocalGroundGoal, [close], Reason: "close_platform_base");
                        }
                        ground = FindGroundStrikeApproach(pawn, navigation, start, active.Target, canStrikeFrom);
                        strikeApproach = ground.HasValue;
                    }
                }
                catch (PlatformGround.PlanningDeferred)
                {
                    return Pending;
                }
            }
            if (ground is { } walk)
            {
                var path = walk.Corridor?.Select(checkpoint => checkpoint.Position).ToList() ?? [];
                path.Add(walk.Position);
                if (walkTail) path.Add(active.Target);
                var groundPlan = new NavigationPlan(NavigationStatus.Walk, path,
                    Reason: walkTail ? "walkable_nav_connector" : strikeApproach ? "walk_to_knife_contact" : null,
                    DirectWalkTail: walkTail);
                if (strikeApproach)
                {
                    // A verified reachable knife stance already reaches the
                    // enemy. It does not require climbing to the enemy's feet.
                    _requests.Remove(id);
                    onKnifeApproach?.Invoke(walk);
                    return groundPlan;
                }
                active = active with { GroundRoute = groundPlan };
            }
            active = active with { GroundChecked = true };
        }
        _traces.Begin(tick);
        _candidateChecks = 0;
        int window = tick / 128;
        if (window != _resolutionWindow) { _resolutionWindow = window; _resolved.Clear(); }

        var physics = new Physics(ConVar.Find("sv_jump_impulse")?.GetPrimitiveValue<float>() ?? 0,
            ConVar.Find("sv_gravity")?.GetPrimitiveValue<float>() ?? 0, MaximumGroundSpeed(pawn),
            ConVar.Find("sv_airaccelerate")?.GetPrimitiveValue<float>() ?? 0);
        Vector3? CloseTarget(PlatformJump jump) => SearchReturn.Near(jump.Landing, active.Target, 112, 24)
            ? active.Target : null;
        int candidates = 0;
        void CheckCandidate()
        {
            if (++candidates > 2) throw PlatformGround.PlanningDeferred.Instance;
        }
        try
        {
            // Resolution can move the launch or landing enough that two raw
            // estimates become the same physical route. Apply this pawn's
            // retry history to the resolved route without poisoning the cache.
            var plan = navigation.FindPlan(active.Start, active.Target, input,
                jump => Resolve(pawn, jump, physics, Lane, CloseTarget(jump)) is { } resolved && input.MayTry(resolved),
                Lane, mergeNativeLegs: true,
                mayUse: jump => !_resolved.TryGetValue((jump, physics, CloseTarget(jump)), out var cached) ||
                    cached is not null && input.MayTry(cached),
                mayWalk: (from, to) => _lanes.MayWalk(tick, from, to), checkCandidate: CheckCandidate,
                initialYaw: active.InitialYaw);
            if (active.GroundRoute is { } fallback && plan.Status is NavigationStatus.Walk or NavigationStatus.NoRoute)
            {
                _requests.Remove(id);
                return fallback;
            }
            if (plan.Status == NavigationStatus.NoRoute)
            {
                var local = FindLocalDeckHop(pawn, active, input, physics, Lane);
                if (local?.Entry is { } localEntry)
                    plan = new(NavigationStatus.Jump, [localEntry], local);
                else if (FindPlatformBase(pawn, active, Lane) is { } below)
                    plan = SearchReturn.Near(active.Start, below, 64, ParkourNavigation.NativeStepHeight)
                        ? new(NavigationStatus.LocalGroundGoal, [below], Reason: "close_platform_base")
                        : NavigationPlan.NativeGroundGoal(below) with { Reason = "approach_platform_base" };
                _requests.Remove(id);
                return plan;
            }
            _requests.Remove(id);
            if (plan.Jump is not { } selected || Resolve(pawn, selected, physics, Lane, CloseTarget(selected)) is not { } resolved) return plan;
            var points = plan.GroundPath.ToList();
            var originalEntry = selected.Entry ?? selected.Takeoff;
            var entry = resolved.Entry ?? resolved.Takeoff;
            if (!Lane(originalEntry, entry)) return NavigationPlan.Unavailable("resolved_entry_disconnected");
            if (!SearchReturn.Near(originalEntry, entry, 2, 2)) points.Add(entry);
            else if (points.Count > 0) points[^1] = entry;
            return plan with { GroundPath = points, Jump = resolved };
        }
        catch (PlatformGround.PlanningDeferred)
        {
            _requests[id] = active with { LastTick = tick };
            return Pending;
        }
    }

    private bool CanEnterGroundRoute(CCSPlayerPawn pawn, Vector3 origin, Vector3 point, int tick)
    {
        _traces.Begin(tick);
        try
        {
            return _lanes.Query(tick, origin, point, () => PlatformGround.HasGroundLane(pawn, origin, point, _traces));
        }
        catch (PlatformGround.PlanningDeferred)
        {
            // A verified shortcut is optional. Keep the native NAV corridor.
            return false;
        }
    }

    internal NavigationIngressGoal? FindGroundStrikeApproach(CCSPlayerPawn pawn, ParkourNavigation navigation,
        Vector3 origin, Vector3 target, Func<Vector3, bool?> canStrikeFrom)
    {
        int tick = Server.TickCount;
        _traces.Begin(tick);
        // Leave space for both hulls, and leave the native arrival radius
        // inside the conservative 64 HU swing reach.
        var candidates = new List<NavigationSearchCandidate>();
        foreach (var candidate in navigation.GroundGoalsNear(target, 40, 48, minimumRadius: 32)
            .OrderBy(candidate => Vector3.DistanceSquared(candidate.Position, target)).Take(8))
            if (PlatformGround.SupportedPoint(pawn, candidate.Position, 12, _traces) is { } supported)
                candidates.Add(candidate with { Position = supported });

        var entrances = candidates.ToLookup(candidate => candidate.AreaId);
        var rejected = new HashSet<Vector3>();
        for (int i = 0; i < 3 && navigation.FindShortestIngress(origin, entrances, rejected,
            canWalkEntry: point => CanEnterGroundRoute(pawn, origin, point, tick)) is { } route; i++)
        {
            if (canStrikeFrom(route.Position) is not { } clear) throw PlatformGround.PlanningDeferred.Instance;
            if (clear) return route;
            rejected.Add(route.Position);
        }
        return null;
    }

    private Vector3? FindPlatformBase(CCSPlayerPawn pawn, Request request, Func<Vector3, Vector3, bool> lane)
    {
        if (request.Target.Z <= request.Start.Z + ParkourNavigation.NativeStepHeight ||
            !SearchReturn.Near(request.Start, request.Target, 224, 160)) return null;

        // Advance toward the obstacle only on supported ground. Replan from
        // the new position, which may expose a run-up the old position could not reach.
        var target = new Vector2(request.Target.X, request.Target.Y);
        float distance = Vector2.Distance(new(request.Start.X, request.Start.Y), target);
        foreach (var point in PlatformGround.FindBelow(pawn, request.Start, request.Target, _traces))
        {
            if (Vector2.Distance(new(point.X, point.Y), target) > distance - 8 ||
                SearchReturn.Near(request.Start, point, 8, 16) || !lane(request.Start, point)) continue;
            return point;
        }
        return null;
    }

    internal static NavigationIngressGoal? FindPursuitPlatformBase(CCSPlayerPawn pawn, ParkourNavigation navigation,
        Vector3 position, Vector3 target)
    {
        // The bot may start on another deck, so rank supported NAV points
        // below the player rather than filtering them against the bot's Z.
        var candidates = new List<NavigationSearchCandidate>();
        foreach (var candidate in navigation.GetSearchCandidates(new TrainingMovementArea(target, []), target, 0)
            .Where(candidate => candidate.Position.Z <= target.Z - 24 && SearchReturn.Near(candidate.Position, target, 112, 160))
            .Take(12))
        {
            if (PlatformGround.SupportedPoint(pawn, candidate.Position, 12) is { } floor && floor.Z <= target.Z - 24)
                candidates.Add(candidate with { Position = floor });
        }
        return candidates.Count == 0 ? null : navigation.FindShortestIngress(position, candidates.ToLookup(candidate => candidate.AreaId));
    }

    private PlatformJump? FindLocalDeckHop(CCSPlayerPawn pawn, Request request, PlatformJumpInput input,
        Physics physics, Func<Vector3,Vector3,bool> lane)
    {
        // Only a nearby destination from a real sighting can supply the
        // missing edge. Imported clips and native paths keep priority.
        if (!SearchReturn.Near(request.Start, request.Target, 224, 160) ||
            request.Target.Z > request.Start.Z + 66) return null;
        var delta = new Vector2(request.Target.X - request.Start.X, request.Target.Y - request.Start.Y);
        float distance = delta.Length();
        if (distance < 24) return null;
        var direction = delta / distance;
        foreach (float advance in new[] { 0f, 24f, 48f, 72f })
        {
            if (advance > distance - 24) break;
            var point = request.Start + new Vector3(direction * advance, 0);
            if (PlatformGround.SupportedPoint(pawn, point, 10, _traces) is not { } takeoff ||
                !lane(request.Start, takeoff)) continue;
            string id = FormattableString.Invariant($"live-deck-{takeoff.X:F0}-{takeoff.Y:F0}-{takeoff.Z:F0}-{request.Target.X:F0}-{request.Target.Y:F0}-{request.Target.Z:F0}");
            var estimate = new PlatformJump(takeoff, request.Target, direction * 180, request.Start, id,
                EstimateMotion: true);
            if (input.MayTry(estimate) && Resolve(pawn, estimate, physics, lane, request.Target) is { Entry: { } entry } resolved &&
                input.MayTry(resolved) && lane(request.Start, entry)) return resolved;
        }
        return null;
    }

    public void Forget(nint pawn) => _requests.Remove(pawn);

    internal static float MaximumGroundSpeed(CCSPlayerPawn pawn)
    {
        if(pawn.WeaponServices?.ActiveWeapon?.Value is { IsValid:true } weapon)
        {
            var data=new CCSWeaponBase(weapon.Handle).VData;
            if(data is not null)
            {
                var values=data.MaxSpeed.Values;
                if(values.Length>0&&float.IsFinite(values[0])&&values[0]>0)return values[0];
            }
        }
        float fallback=pawn.MovementServices?.Maxspeed??0;
        return float.IsFinite(fallback)&&fallback>0?fallback:0;
    }
    private PlatformJump? Resolve(CCSPlayerPawn pawn, PlatformJump jump, Physics physics,
        Func<Vector3,Vector3,bool> lane, Vector3? target)
    {
        var key = (jump, physics, target);
        if (_resolved.TryGetValue(key,out var resolved)) return resolved;
        if (!jump.Executable || physics.Speed <= 0 || !jump.EstimateMotion &&
            (jump.Motion is { } motion && !motion.IsCompatible(physics.Gravity, physics.Impulse, physics.AirAcceleration) ||
             jump.LaunchVelocity.Length() > physics.Speed + .01f)) return _resolved[key] = null;
        if (++_candidateChecks > 3) throw PlatformGround.PlanningDeferred.Instance;
        // A player occupying a recorded landing makes its fixed controls
        // unusable. Derive a separate estimate from that compatible recording;
        // the original controls and flight remain attached to the shared source.
        var estimate = !jump.EstimateMotion && jump.Controls is not null && jump.Motion is { Ready: true } &&
            target is { } occupant && !PlatformGround.HasRoomBesideTarget(jump, occupant)
            ? jump with { Controls = null, EstimateMotion = true } : jump;
        bool HasClearance(PlatformJump candidate) =>
            (!estimate.EstimateMotion || target is not { } enemy || PlatformGround.HasRoomBesideTarget(candidate, enemy)) &&
            PlatformGround.CanPlanPreset(pawn, candidate, _traces);
        if (estimate.EstimateMotion)
            return _resolved[key] = PlatformJumpLanding.ResolveEstimate(estimate, physics.Impulse, physics.Gravity, physics.Speed,
                (point,height) => PlatformGround.SupportedPoint(pawn, point, height, _traces), lane, HasClearance);
        if (HasClearance(jump)) return _resolved[key] = jump;
        // A curved recorded run-up can have a blocked straight shortcut from
        // its first observation. Keep the recorded launch and flight, and use
        // a later observed ground entry only after checking both connections.
        if (jump.Controls is not null && jump.Observations is { } observations)
        {
            var originalEntry = jump.Entry ?? jump.Takeoff;
            foreach (var observation in observations.TakeWhile(frame => frame.Grounded == true))
            {
                var entry = observation.Position;
                if (entry == originalEntry || !jump.AtRunupEntry(entry) || !lane(originalEntry, entry)) continue;
                var candidate = jump with { Entry = entry };
                if (HasClearance(candidate)) return _resolved[key] = candidate;
            }
        }
        return _resolved[key] = null;
    }
}
