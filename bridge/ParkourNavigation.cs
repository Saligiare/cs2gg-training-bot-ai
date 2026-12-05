using System.Numerics;
using System.Text.Json;

namespace CS2GGTrainingAim;

internal readonly record struct NavigationSearchCandidate(long Id, int AreaId, Vector3 Position);
internal readonly record struct NavigationIngressCheckpoint(Vector3 Position, float RemainingDistance);
internal readonly record struct NavigationIngressGoal(Vector3 Position, float Distance,
    IReadOnlyList<NavigationIngressCheckpoint>? Corridor = null)
{
    public Vector3? Checkpoint => Corridor is { Count: > 0 } ? Corridor[0].Position : null;
}
internal sealed record NavigationIngressEntrances(
    ILookup<int, NavigationSearchCandidate> All, ILookup<int, NavigationSearchCandidate> Interior)
{
    public static NavigationIngressEntrances From(TrainingMovementArea area, IReadOnlyList<NavigationSearchCandidate> candidates) =>
        new(candidates.ToLookup(candidate => candidate.AreaId),
            candidates.Where(candidate => area.ContainsWithMargin(candidate.Position, 24)).ToLookup(candidate => candidate.AreaId));
}

// Native NAV edges describe ground routes. Dataset jumps are additional,
// directed edges, so an upper takeoff is reached through its lower links.
internal sealed class ParkourNavigation
{
    internal const float NativeStepHeight = 18;
    private sealed record Area(int Id, int[] Links, Vector3[] Polygon)
    {
        public (Vector2 Min, Vector2 Max) Bounds { get; } = BoundsOf(Polygon.Select(point => new Vector2(point.X, point.Y)));
    }
    private sealed record Edge(int To, float Cost, PlatformJump? Jump = null, bool GroundLane = false,
        Vector3[]? Via = null, (Vector3 Exit, Vector3 Arrival)? Portal = null);
    private readonly record struct RouteNode(int Area, Vector3 Position);
    private readonly Area[] _areas;
    private readonly Dictionary<int, Area> _nativeAreas;
    private readonly Dictionary<int, Vector3> _positions = [];
    private readonly Dictionary<int, List<Edge>> _edges = [];
    private readonly Dictionary<PlatformJump, int> _landings = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _ladderEnds = [];
    private readonly List<PlatformJump> _jumps;
    private readonly float _distanceScale = 1;

    public ParkourNavigation(JsonElement rows, IReadOnlyList<PlatformJump> jumps, JsonElement ladders = default,
        bool groundOnly = false)
    {
        _jumps = [.. jumps];
        _areas = rows.EnumerateArray().Select(row => new Area(row[0].GetInt32(),
            row[1].EnumerateArray().Select(value => value.GetInt32()).ToArray(),
            row[2].EnumerateArray().Select(Point).ToArray())).ToArray();
        foreach (var area in _areas)
        {
            _positions[area.Id] = area.Polygon.Aggregate(Vector3.Zero, (sum, point) => sum + point) / area.Polygon.Length;
            _edges[area.Id] = [];
        }
        _nativeAreas = _areas.ToDictionary(area => area.Id);
        var ladderLinks = new HashSet<(int From, int To)>();
        if (ladders.ValueKind == JsonValueKind.Array)
            foreach (var link in ladders.EnumerateArray())
                ladderLinks.Add((link[0].GetInt32(), link[1].GetInt32()));
        foreach (var area in _areas)
            foreach (int next in area.Links)
                if (!ladderLinks.Contains((area.Id, next)) && _positions.TryGetValue(next, out var position))
                {
                    var (from, to) = Boundary(area.Polygon, _nativeAreas[next].Polygon);
                    PlatformJump? jump = null;
                    if (to.Z > from.Z + NativeStepHeight)
                    {
                        if (groundOnly) continue;
                        from = Inset(from, _positions[area.Id], 12);
                        to = Inset(to, position, 18);
                        var direction = new Vector2(to.X - from.X, to.Y - from.Y);
                        direction = direction.LengthSquared() > 1 ? Vector2.Normalize(direction) : Vector2.UnitX;
                        Vector3 entry = from;
                        foreach (float distance in new[] { 56f, 40f, 32f })
                        {
                            var trial = from - new Vector3(direction * distance, 0);
                            if (FloorAt(area.Polygon, trial) is not { } floor) continue;
                            entry = trial with { Z = floor };
                            break;
                        }
                        jump = new(from, to, direction * 180, entry, $"native-nav-{area.Id}-{next}",
                            Priority: 4, EstimateMotion: true);
                        _jumps.Add(jump);
                    }
                    if (jump is null)
                    {
                        var portal = SharedPortal(area.Polygon, _nativeAreas[next].Polygon) ?? (from, to);
                        _edges[area.Id].Add(new(next, Vector3.Distance(_positions[area.Id], position),
                            Via: [portal.Item1, portal.Item2], Portal: portal));
                    }
                }
        foreach (var (from, to) in ladderLinks)
        {
            if (!_positions.TryGetValue(from, out var start) || !_positions.TryGetValue(to, out var end)) continue;
            // MoveTo follows the engine's ladder path. Keep these edges out
            // of both straight-line ground checks and custom jump synthesis.
            _edges[from].Add(new(to, Vector3.Distance(start, end), Via: [start, end], Portal: (start, end)));
            _ladderEnds.Add(to);
        }
        if (groundOnly) return;
        foreach (var jump in _jumps)
        {
            int from = Node(jump.Entry ?? jump.Takeoff);
            int takeoff = Node(jump.Takeoff);
            int to = Node(jump.Landing);
            _landings.Add(jump, to);
            float cost = 256 + Vector3.Distance(jump.Takeoff, jump.Landing) + jump.Priority * 16;
            _edges[from].Add(new(to, cost, jump));
            float span = Vector3.Distance(_positions[from], _positions[to]);
            if (span > 0) _distanceScale = MathF.Min(_distanceScale, cost / span);
            // A recorded takeoff can itself be outside native NAV. Keep its
            // ground connection to the run-up in the graph; runtime support
            // checks still decide whether either direction can be walked.
            if (takeoff != from)
            {
                _edges[takeoff].Add(new(from, Vector3.Distance(_positions[takeoff], _positions[from]), GroundLane: true));
                _edges[from].Add(new(takeoff, Vector3.Distance(_positions[from], _positions[takeoff]), GroundLane: true));
            }
        }
        var nodes = _positions.ToArray();
        foreach (var (from, a) in nodes)
            foreach (var (to, b) in nodes)
                if (from != to && (from < 0 || to < 0) && SearchReturn.Near(a, b, 112, 12))
                    _edges[from].Add(new(to, Vector3.Distance(a, b), GroundLane: true));
    }

    // Compatibility lookup for callers interested only in the first jump.
    public PlatformJump? FindApproach(Vector3 bot, Vector3 player, PlatformJumpInput input,
        Func<PlatformJump, bool>? usable, Func<Vector3, Vector3, bool>? walkable = null) =>
        FindPlan(bot, player, input, usable, walkable).Jump;

    public NavigationPlan FindPlan(Vector3 bot, Vector3 player, PlatformJumpInput input,
        Func<PlatformJump, bool>? usable, Func<Vector3, Vector3, bool>? walkable = null,
        TrainingMovementArea? bounds = null, Func<Vector3, bool>? allowedGoal = null, bool mergeNativeLegs = false,
        Func<PlatformJump, bool>? mayUse = null, Func<Vector3, Vector3, bool>? mayWalk = null,
        Action? checkCandidate = null, float? initialYaw = null)
    {
        if (!mergeNativeLegs || usable is null)
            return FindPlanCore(bot, player, input, usable, walkable, bounds, allowedGoal, mergeNativeLegs, initialYaw: initialYaw);

        // First find a route using the inexpensive graph. Only the jump links
        // on a complete candidate path require live clearance. A rejected
        // link is excluded and the same graph can still find an alternative.
        var checkedJumps = new Dictionary<PlatformJump, bool>(ReferenceEqualityComparer.Instance);
        var checkedLanes = new Dictionary<(Vector3, Vector3), bool>();
        bool CheckLane(Vector3 from, Vector3 to)
        {
            if (!checkedLanes.TryGetValue((from, to), out bool clear))
                checkedLanes[(from, to)] = clear = walkable!(from, to);
            return clear;
        }
        bool CheckJump(PlatformJump jump)
        {
            if (!checkedJumps.TryGetValue(jump, out bool clear)) checkedJumps[jump] = clear = usable(jump);
            return clear;
        }
        while (true)
        {
            bool rejected = false;
            var result = FindPlanCore(bot, player, input,
                jump => checkedJumps.GetValueOrDefault(jump, true) && (mayUse?.Invoke(jump) ?? true),
                walkable is null ? null : (from, to) => checkedLanes.GetValueOrDefault((from, to), true) &&
                    (mayWalk?.Invoke(from, to) ?? true),
                bounds, allowedGoal, mergeNativeLegs, jump => !(rejected = !CheckJump(jump)),
                walkable is null ? null : CheckLane,
                walkable is null ? null : (from, to) => !(rejected = !CheckLane(from, to)), checkCandidate, initialYaw);
            if (!rejected) return result;
        }
    }

    // An optimistic graph query only decides whether to ask the live traversal
    // planner. Its clearance checks still own permission to execute any jump.
    public bool HasTraversalShortcut(Vector3 bot, Vector3 player, PlatformJumpInput input, float? initialYaw = null) =>
        FindPlanCore(bot, player, input, input.MayTry, (_, _) => true, null, null, true,
            validateDirect: (_, _) => false, initialYaw: initialYaw).Jump is not null;

    private NavigationPlan FindPlanCore(Vector3 bot, Vector3 player, PlatformJumpInput input,
        Func<PlatformJump, bool>? usable, Func<Vector3, Vector3, bool>? walkable,
        TrainingMovementArea? bounds, Func<Vector3, bool>? allowedGoal, bool mergeNativeLegs,
        Func<PlatformJump, bool>? validateSelected = null, Func<Vector3, Vector3, bool>? validateDirect = null,
        Func<Vector3, Vector3, bool>? validateSelectedLane = null, Action? checkCandidate = null, float? initialYaw = null)
    {
        bool InRoom(Vector3 a, Vector3 b) => (bounds is null || bounds.ContainsSegment(a, b)) &&
            (allowedGoal is null || allowedGoal(b));
        var lanes = new Dictionary<(Vector3 From, Vector3 To), bool>();
        bool Lane(Vector3 a, Vector3 b)
        {
            if (!InRoom(a, b)) return false;
            if (walkable is null) return true;
            if (!lanes.TryGetValue((a, b), out bool clear)) lanes[(a, b)] = clear = walkable(a, b);
            return clear;
        }
        if (bounds is not null && (!bounds.Contains(bot) || !bounds.Contains(player)))
            return NavigationPlan.Unavailable("outside_room");
        // Same-height alone is not proof of a walkable route (walls, gaps).
        if (walkable is not null && InRoom(bot, player) && (validateDirect?.Invoke(bot, player) ?? Lane(bot, player)))
            return new(NavigationStatus.Walk, [player]);
        const int LiveStartNode = int.MaxValue;
        int? start = Locate(bot);
        int[]? nearbyLandings = null;
        if (start is null)
        {
            if (walkable is null) return NavigationPlan.Unavailable("start_off_mesh");
            // Estimated jumps may land beside their authored point on the
            // same deck. Reconnect through a live ground lane from that pose.
            nearbyLandings = _landings.Values.Distinct()
                .Where(node => SearchReturn.Near(bot, _positions[node], 72, 8)).ToArray();
            if (nearbyLandings.Length == 0) return NavigationPlan.Unavailable("start_off_mesh");
            start = LiveStartNode;
        }
        int? target = Locate(player, nativeOnly: true);
        bool liveExit = !target.HasValue && walkable is not null;
        const int DestinationNode = int.MinValue;
        var goals = target.HasValue ? new HashSet<int> { target.Value } :
            walkable is not null
                // A player may move along a platform with no native NAV after
                // landing. Attach the current target through a supported live
                // lane instead of requiring the original sample's exact point.
                ? _landings.Values.Concat(_ladderEnds).ToHashSet()
                : _jumps.Where(jump => jump.WithinPresetLanding(player)).Select(jump => _landings[jump]).ToHashSet();
        if (goals.Count == 0) return NavigationPlan.Unavailable("target_off_mesh");
        var firstNode = new RouteNode(start.Value, bot);
        IEnumerable<Edge> QueryEdges(RouteNode node)
        {
            if (node.Area == LiveStartNode)
            {
                foreach (int landing in nearbyLandings!)
                    yield return new(landing, 0, GroundLane: true);
                yield break;
            }
            foreach (var edge in _edges[node.Area]) yield return edge;
            if (!goals.Contains(node.Area)) yield break;
            var from = node.Position;
            if (liveExit)
            {
                // Validate only reached landing nodes, not every landing on
                // the map. Include the actual exit in the shortest-path cost.
                if (!Lane(from, player)) yield break;
                yield return new(DestinationNode, 0, GroundLane: true, Via: [player]);
            }
            else
            {
                // A direct same-area shortcut still needs the live lane when
                // provided. Native links reached through other areas retain
                // their engine step/obstacle traversal semantics.
                if (node == firstNode && !Lane(from, player)) yield break;
                yield return new(DestinationNode, 0, GroundLane: node == firstNode && validateSelectedLane is not null, Via: [player]);
            }
        }
        // Both walking and traversal retain their actual portal arrival.
        // Collapsing an area to its center overcharges broad polygons and can
        // make a short stair route appear longer than an optional jump.
        var queue = new PriorityQueue<(RouteNode Node, float Cost), float>();
        var costs = new Dictionary<RouteNode, float> { [firstNode] = 0 };
        var previous = new Dictionary<RouteNode, (RouteNode From, Edge Edge)>();
        queue.Enqueue((firstNode, 0), 0);
        while (queue.TryDequeue(out var current, out _))
        {
            var (node, cost) = current;
            if (cost > costs[node]) continue;
            if (node.Area == DestinationNode)
            {
                checkCandidate?.Invoke();
                var steps = new List<(RouteNode From, RouteNode To, Edge Edge)>();
                while (previous.TryGetValue(node, out var step))
                { steps.Add((step.From, node, step.Edge)); node = step.From; }
                steps.Reverse();
                foreach (var (origin, _, edge) in steps)
                {
                    var from = origin.Position;
                    if (edge.Jump is { } hop)
                    {
                        if (validateSelectedLane?.Invoke(from, hop.Entry ?? hop.Takeoff) == false ||
                            validateSelected?.Invoke(hop) == false)
                            return NavigationPlan.Unavailable("jump_clearance_rejected");
                    }
                    else if (edge.GroundLane && validateSelectedLane is not null)
                    {
                        foreach (var point in edge.Via ?? [_positions[edge.To]])
                        {
                            if (!validateSelectedLane(from, point)) return NavigationPlan.Unavailable("ground_lane_blocked");
                            from = point;
                        }
                    }
                }
                var points = new List<Vector3>();
                Vector3 cursor = bot;
                for (int index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    if (step.Edge.Jump is { } jump)
                    {
                        var entry = jump.Entry ?? jump.Takeoff;
                        if (!Lane(cursor, entry) || validateSelectedLane?.Invoke(cursor, entry) == false)
                            return NavigationPlan.Unavailable("entry_disconnected");
                        points.Add(entry);
                        return new(NavigationStatus.Jump, points, jump);
                    }
                    var leg = step.Edge.Via ?? [_positions[step.Edge.To]];
                    if (mergeNativeLegs && IsNativeLeg(step.Edge))
                    {
                        // MoveTo already follows these native connections. A
                        // sequence of individual goals can send it across the
                        // same portal repeatedly and interrupt its own path.
                        while (index + 1 < steps.Count && IsNativeLeg(steps[index + 1].Edge))
                            step = steps[++index];
                        leg = [step.To.Position];
                    }
                    foreach (var point in leg)
                    {
                        // Native walk links include engine step-up traversal. A
                        // straight hull sweep is not a step-movement simulation.
                        if (!InRoom(cursor, point) || step.Edge.GroundLane && !Lane(cursor, point))
                            return NavigationPlan.Unavailable("ground_lane_blocked");
                        if (!SearchReturn.Near(cursor, point, 2, 2)) points.Add(point);
                        cursor = point;
                    }
                }
                if (!InRoom(cursor, player) || cursor != player && liveExit && !Lane(cursor, player))
                    return NavigationPlan.Unavailable("target_disconnected");
                if (points.Count == 0 || points[^1] != player) points.Add(player);
                return new(NavigationStatus.Walk, points);
            }
            foreach (var edge in QueryEdges(node))
            {
                var from = node.Position;
                Vector3 nextPosition;
                float edgeCost = 0;
                if (edge.Jump is { } jump)
                {
                    if (!input.MayTry(jump) || bounds is not null && !bounds.ContainsJump(jump)) continue;
                    var entry = jump.Entry ?? jump.Takeoff;
                    edgeCost = edge.Cost + Vector3.Distance(from, entry) + Vector3.Distance(entry, jump.Takeoff);
                    nextPosition = jump.Landing;
                }
                else
                {
                    bool clear = true;
                    foreach (var point in edge.Via ?? [_positions[edge.To]])
                    {
                        if (!InRoom(from, point))
                        { clear = false; break; }
                        edgeCost += Vector3.Distance(from, point);
                        from = point;
                    }
                    if (!clear) continue;
                    nextPosition = from;
                }
                var nextNode = new RouteNode(edge.To, nextPosition);
                if (node == firstNode && initialYaw is { } yaw && float.IsFinite(yaw))
                {
                    var first = edge.Jump is { } firstJump
                        ? new[] { firstJump.Entry ?? firstJump.Takeoff, firstJump.Takeoff, firstJump.Landing }
                        : edge.Via ?? [_positions[edge.To]];
                    foreach (var point in first)
                    {
                        var direction = new Vector2(point.X - bot.X, point.Y - bot.Y);
                        if (direction.LengthSquared() < 1) continue;
                        float radians = yaw * MathF.PI / 180;
                        float alignment = Vector2.Dot(Vector2.Normalize(direction), new(MathF.Cos(radians), MathF.Sin(radians)));
                        edgeCost += 48 * (1 - Math.Clamp(alignment, -1, 1));
                        break;
                    }
                }
                float nextCost = cost + edgeCost;
                if (costs.TryGetValue(nextNode, out float oldCost) && oldCost <= nextCost) continue;
                from = node.Position;
                if (edge.Jump is { } climb && (usable is not null && !usable(climb) || !Lane(from, climb.Entry ?? climb.Takeoff))) continue;
                if (edge.GroundLane)
                {
                    if (walkable is null) continue;
                    bool clear = true;
                    foreach (var point in edge.Via ?? [_positions[edge.To]])
                    {
                        if (!Lane(from, point)) { clear = false; break; }
                        from = point;
                    }
                    if (!clear) continue;
                }
                costs[nextNode] = nextCost;
                previous[nextNode] = (node, edge);
                float remaining = mergeNativeLegs && nextNode.Area != DestinationNode
                    ? _distanceScale * Vector3.Distance(nextPosition, player) : 0;
                queue.Enqueue((nextNode, nextCost), nextCost + remaining);
            }
        }
        return NavigationPlan.Unavailable("disconnected_or_rejected");
    }

    private static bool IsNativeLeg(Edge edge) =>
        edge.To >= 0 && edge.Jump is null && !edge.GroundLane && edge.Via is not null;

    // MoveTo can complete slightly before its goal. Prefer a goal far enough
    // inside to physically cross the boundary, with a fallback for thin areas.
    public NavigationIngressGoal? FindShortestIngress(Vector3 origin, NavigationIngressEntrances entrances,
        IReadOnlySet<Vector3>? excluded = null) =>
        FindShortestIngress(origin, entrances.Interior, excluded) ?? FindShortestIngress(origin, entrances.All, excluded);

    public NavigationIngressGoal? FindShortestGroundRoute(Vector3 origin, Vector3 target,
        Func<Vector3,bool>? canWalkEntry = null)
    {
        if (Locate(target, nativeOnly: true, nearestFloor: true) is not { } areaId ||
            !_nativeAreas.TryGetValue(areaId, out var area)) return null;
        var destination = ClosestFloorPoint(area.Polygon, target);
        if (!SearchReturn.Near(destination, target, 48, 12)) return null;

        // Resolve only the target's own floor. Nearby points on another deck
        // belong to the existing elevated-route planner, not ground pursuit.
        var candidate = new NavigationSearchCandidate((long)areaId << 32, areaId, destination);
        return FindShortestIngress(origin, new[] { candidate }.ToLookup(item => item.AreaId), canWalkEntry: canWalkEntry);
    }

    public NavigationIngressGoal? FindGroundRouteBesideTarget(Vector3 origin, Vector3 target,
        Func<Vector3, Vector3, bool> canWalk, Func<Vector3, bool> canWalkEntry)
    {
        if (Locate(origin, nativeOnly: true, nearestFloor: true) is not { } startArea) return null;
        // Some NAV strips on the same physical floor have no directed link.
        // A nearby endpoint is eligible only if the standing hull can walk
        // the rest of the way to the actual target.
        var reachable = GroundGoalsNear(target, 96, 12).OrderBy(candidate => Vector3.DistanceSquared(candidate.Position, target))
            .Take(8).Where(candidate => canWalk(candidate.Position, target)).ToLookup(candidate => candidate.AreaId);
        return FindShortestIngress(origin, reachable, liveArea: startArea, canWalkEntry: canWalkEntry);
    }

    public IEnumerable<NavigationSearchCandidate> GroundGoalsNear(Vector3 target, float radius, float floorTolerance,
        float minimumRadius = 0)
    {
        var targetXY = new Vector2(target.X, target.Y);
        foreach (var area in _areas)
        {
            var (min, max) = area.Bounds;
            if (Vector2.DistanceSquared(targetXY, Vector2.Clamp(targetXY, min, max)) > radius * radius) continue;
            var closest = ClosestFloorPoint(area.Polygon, target);
            var point = Inset(closest, _positions[area.Id], 12);
            if (minimumRadius > 0 && SearchReturn.Near(point, target, minimumRadius, float.PositiveInfinity))
            {
                // An inset can still put the two hulls too close together.
                // Move the stance outward on this same NAV surface before rejecting it.
                var offset = new Vector2(point.X, point.Y) - targetXY;
                if (offset.LengthSquared() < .01f)
                    offset = new Vector2(_positions[area.Id].X, _positions[area.Id].Y) - targetXY;
                if (offset.LengthSquared() < .01f) continue;
                float distance = (minimumRadius + radius) * .5f;
                point = ClosestFloorPoint(area.Polygon, target + new Vector3(Vector2.Normalize(offset) * distance, 0));
                if (SearchReturn.Near(point, target, minimumRadius, float.PositiveInfinity)) continue;
            }
            if (FloorAt(area.Polygon, point) is not { } floor) continue;
            point.Z = floor;
            if (SearchReturn.Near(point, target, radius, floorTolerance))
                yield return new((long)area.Id << 32, area.Id, point);
        }
    }

    public NavigationIngressGoal? FindShortestIngress(Vector3 origin,
        ILookup<int, NavigationSearchCandidate> entrances, IReadOnlySet<Vector3>? excluded = null, int? liveArea = null,
        Func<Vector3,bool>? canWalkEntry = null)
    {
        int? area = liveArea ?? Locate(origin, nativeOnly: true, nearestFloor: true);
        if (!area.HasValue || !_nativeAreas.TryGetValue(area.Value, out var start) || entrances.Count == 0)
            return null;
        // The bundled topology may differ from a changed live map. Require
        // a nearby ground surface before using it to rank entrances.
        if (!SearchReturn.Near(ClosestFloorPoint(start.Polygon, origin), origin, 48, 12)) return null;

        // Distinct arrival points in the same polygon have different costs
        // to leave it. Use directed portal arrivals rather than area centers
        // to avoid charging for a detour across the middle of each polygon.
        var first = (Area: area.Value, Point: origin);
        var costs = new Dictionary<(int Area, Vector3 Point), float> { [first] = 0 };
        var previous = new Dictionary<(int Area, Vector3 Point), (int Area, Vector3 Point)>();
        var pending = new PriorityQueue<(int Area, Vector3 Point), float>();
        pending.Enqueue(first, 0);
        NavigationIngressGoal? best = null;
        var bestArrival = first;
        float bestCost = float.PositiveInfinity;
        while (pending.TryDequeue(out var node, out float distance))
        {
            if (distance >= bestCost) break;
            if (distance > costs[node]) continue;
            foreach (var entrance in entrances[node.Area])
            {
                if (excluded?.Contains(entrance.Position) == true) continue;
                float total = distance + Vector3.Distance(node.Point, entrance.Position);
                if (total >= bestCost) continue;
                best = new(entrance.Position, total);
                bestArrival = node;
                bestCost = total;
            }
            foreach (var edge in _edges[node.Area])
            {
                if (!IsNativeLeg(edge)) continue;
                var leg = edge.Via!;
                // Ordinary NAV links have an exit and an arrival point.
                // Ladders use the native area centers in the bundled data.
                var (exit, arrival) = edge.Portal ??
                    (leg.Length > 1 ? (leg[0], leg[1]) : (_positions[node.Area], leg[0]));
                float nextCost = distance + Vector3.Distance(node.Point, exit) + Vector3.Distance(exit, arrival);
                var next = (edge.To, arrival);
                if (nextCost >= bestCost || costs.TryGetValue(next, out float oldCost) && oldCost <= nextCost) continue;
                costs[next] = nextCost;
                previous[next] = node;
                pending.Enqueue(next, nextCost);
            }
        }
        if (best is not { } route) return best;
        bool shortRoute = bestCost < 240;
        if (shortRoute && (canWalkEntry is null || !previous.ContainsKey(bestArrival))) return best;
        // Retain a few interior NAV points from this exact directed corridor.
        // After any one of them the engine may still select a longer branch.
        const float checkpointSpacing = 320;
        const float minimumCheckpointDistance = 96;
        float firstLimit = MathF.Min(bestCost * .5f, checkpointSpacing);
        var anchors = new Stack<NavigationIngressCheckpoint>();
        int lastBucket = int.MaxValue;
        var nodeOnRoute = bestArrival;
        for (; !shortRoute && previous.TryGetValue(nodeOnRoute, out var parent); nodeOnRoute = parent)
        {
            var node = nodeOnRoute;
            float distance = costs[node];
            if (distance < minimumCheckpointDistance) break;
            if (bestCost - distance < minimumCheckpointDistance || node.Area == bestArrival.Area) continue;
            int bucket = (int)MathF.Ceiling(MathF.Max(0, distance - firstLimit) / checkpointSpacing);
            if (bucket == lastBucket) continue;
            var checkpoint = Inset(node.Point, _positions[node.Area], 28);
            if (SearchReturn.Near(origin, checkpoint, 72, 24)) continue;
            if (FloorAt(_nativeAreas[node.Area].Polygon, checkpoint) is { } floor)
            {
                checkpoint.Z = floor;
                anchors.Push(new(checkpoint, bestCost - distance + Vector3.Distance(node.Point, checkpoint)));
                lastBucket = bucket;
            }
        }
        var corridor = new List<NavigationIngressCheckpoint>();
        var previousAnchor = new NavigationIngressCheckpoint(origin, bestCost);
        foreach (var anchor in anchors)
        {
            if (anchor.RemainingDistance >= previousAnchor.RemainingDistance ||
                SearchReturn.Near(previousAnchor.Position, anchor.Position, 72, 24)) continue;
            corridor.Add(anchor);
            previousAnchor = anchor;
        }
        // The nearest ordinary checkpoint can lie around a corner and up the
        // stairs. Keep one physically clear entry on the bot's current floor
        // before that leg, using only early portals on this same route.
        if (canWalkEntry is not null && (shortRoute ? !canWalkEntry(route.Position) :
            corridor.Count > 0 && corridor[0].Position.Z > origin.Z + NativeStepHeight))
        {
            int checks = 0;
            for (var node = nodeOnRoute; checks < 3 && previous.TryGetValue(node, out var parent); node = parent)
            {
                if (shortRoute && costs[node] >= minimumCheckpointDistance) continue;
                var entry = Inset(node.Point, _positions[node.Area], 28);
                if (FloorAt(_nativeAreas[node.Area].Polygon, entry) is not { } floor) continue;
                entry.Z = floor;
                if (MathF.Abs(entry.Z - origin.Z) > NativeStepHeight || SearchReturn.Near(origin, entry, 24, 16)) continue;
                checks++;
                if (!canWalkEntry(entry)) continue;
                float remaining = bestCost - costs[node] + Vector3.Distance(node.Point, entry);
                if (corridor.Count > 0 && remaining <= corridor[0].RemainingDistance) continue;
                corridor.Insert(0, new(entry, remaining));
                break;
            }
        }
        return corridor.Count == 0 ? route : route with { Corridor = corridor };
    }

    private static Vector3 ClosestFloorPoint(Vector3[] polygon, Vector3 point)
    {
        if (FloorAt(polygon, point) is { } floor) return point with { Z = floor };
        Vector3 closest = polygon[0];
        float best = Vector3.DistanceSquared(closest, point);
        for (int i = 0; i < polygon.Length; i++)
        {
            var a = polygon[i];
            var edge = polygon[(i + 1) % polygon.Length] - a;
            float length = edge.LengthSquared();
            if (length == 0) continue;
            var candidate = a + edge * Math.Clamp(Vector3.Dot(point - a, edge) / length, 0, 1);
            float distance = Vector3.DistanceSquared(point, candidate);
            if (distance >= best) continue;
            closest = candidate;
            best = distance;
        }
        return closest;
    }

    // A shared edge is a portal, so using its arbitrary corner would add
    // sideways motion to the distance estimate on long room boundaries.
    private static (Vector3, Vector3)? SharedPortal(Vector3[] from, Vector3[] to)
    {
        const float tolerance = .25f;
        (Vector3, Vector3)? portal = null;
        float widest = tolerance;
        for (int i = 0; i < from.Length; i++)
        {
            var a = from[i];
            var exitEdge = from[(i + 1) % from.Length] - a;
            var axis = new Vector2(exitEdge.X, exitEdge.Y);
            float length = axis.Length();
            if (length <= tolerance) continue;
            axis /= length;
            for (int j = 0; j < to.Length; j++)
            {
                var b = to[j];
                var arrivalEdge = to[(j + 1) % to.Length] - b;
                var offset = new Vector2(b.X - a.X, b.Y - a.Y);
                var end = offset + new Vector2(arrivalEdge.X, arrivalEdge.Y);
                if (MathF.Abs(Cross(axis, offset)) > tolerance || MathF.Abs(Cross(axis, end)) > tolerance) continue;
                float begin = Vector2.Dot(axis, offset), finish = Vector2.Dot(axis, end);
                float low = MathF.Max(0, MathF.Min(begin, finish)), high = MathF.Min(length, MathF.Max(begin, finish));
                if (high - low <= widest) continue;
                float middle = (low + high) / 2;
                var exit = a + exitEdge * (middle / length);
                var arrival = b + arrivalEdge * ((middle - begin) / (finish - begin));
                if (arrival.Z > exit.Z + NativeStepHeight) continue;
                portal = (exit, arrival);
                widest = high - low;
            }
        }
        return portal;
    }

    public bool CanWalk(Vector3 from, Vector3 to)
    {
        int? start = Locate(from, nativeOnly: true), end = Locate(to, nativeOnly: true);
        if (!start.HasValue || !end.HasValue) return false;
        var visited = new HashSet<int> { start.Value };
        var queue = new Queue<int>();
        queue.Enqueue(start.Value);
        while (queue.TryDequeue(out int node))
        {
            if (node == end.Value) return true;
            foreach (var edge in _edges[node])
                if (edge.Jump is null && !edge.GroundLane && visited.Add(edge.To)) queue.Enqueue(edge.To);
        }
        return false;
    }

    public IEnumerable<Vector3> NearbyGroundPoints(Vector3 bot, Vector3 player, TrainingMovementArea? searchArea) =>
        _areas.Select(area => _positions[area.Id])
            .Where(point => MathF.Abs(point.Z - bot.Z) <= 24)
            .OrderBy(point => Vector2.DistanceSquared(new(point.X, point.Y), new(player.X, player.Y)))
            .ThenBy(point => searchArea is null || searchArea.Contains(point) ? 0 : 1).Take(24);

    public IReadOnlyList<NavigationSearchCandidate> GetVisibleGroundApproaches(Vector3 bot, Vector3 target)
    {
        var botXY = new Vector2(bot.X, bot.Y);
        var targetXY = new Vector2(target.X, target.Y);
        float approachRadius = MathF.Min(224, Vector2.Distance(botXY, targetXY) - 24);
        if (approachRadius <= 0) return [];
        float radiusSquared = approachRadius * approachRadius;
        var candidates = new List<(NavigationSearchCandidate Candidate, float Distance)>();
        foreach (var area in _areas)
        {
            var (min, max) = area.Bounds;
            if (Vector2.DistanceSquared(targetXY, Vector2.Clamp(targetXY, min, max)) > radiusSquared) continue;
            var nearest = ClosestFloorPoint(area.Polygon, new(targetXY, bot.Z));
            var point = Inset(nearest, _positions[area.Id], 16);
            if (FloorAt(area.Polygon, point) is not { } floor || MathF.Abs(floor - bot.Z) > 24) continue;
            point.Z = floor;
            float distance = Vector2.DistanceSquared(new(point.X, point.Y), targetXY);
            if (distance > radiusSquared || SearchReturn.Near(bot, point, 24, 24)) continue;
            long id = ((long)(uint)area.Id << 32) | uint.MaxValue;
            candidates.Add((new(id, area.Id, point), distance));
        }
        return candidates.OrderBy(item => item.Distance).ThenBy(item => item.Candidate.Id)
            .Take(8).Select(item => item.Candidate).ToArray();
    }

    // These are native ground destinations, not promises that the live engine
    // can reach them. Only the destination is constrained to the activity XY
    // area: native paths may leave it to walk around walls and other obstacles.
    public IReadOnlyList<NavigationSearchCandidate> GetSearchCandidates(
        TrainingMovementArea activity, Vector3 position, int seed)
    {
        var candidates = new List<NavigationSearchCandidate>();
        var triangles = activity.Polygons.Select(polygon => Triangulate(polygon).ToArray()).ToArray();
        var center = new Vector2(activity.Spawn.X, activity.Spawn.Y);
        var radius = new Vector2(TrainingMovementArea.DefaultRadius);
        var bounds = activity.Polygons.Count == 0 ? (Min: center - radius, Max: center + radius) :
            BoundsOf(activity.Polygons.SelectMany(polygon => polygon));
        foreach (var area in _areas)
        {
            if (area.Bounds.Max.X < bounds.Min.X || area.Bounds.Min.X > bounds.Max.X ||
                area.Bounds.Max.Y < bounds.Min.Y || area.Bounds.Min.Y > bounds.Max.Y) continue;
            var polygon = area.Polygon.Select(point => new Vector2(point.X, point.Y)).ToArray();
            for (int region = 0; region < Math.Max(1, activity.Polygons.Count); region++)
            {
                Vector2? selected = null;
                if (activity.Polygons.Count == 0)
                    selected = CircleIntersectionPoint(polygon, center, TrainingMovementArea.DefaultRadius);
                else
                {
                    float largest = 0;
                    foreach (var triangle in triangles[region])
                    {
                        var clipped = Clip(polygon, triangle);
                        float size = MathF.Abs(SignedArea(clipped));
                        if (size <= largest) continue;
                        var point = clipped.Aggregate(Vector2.Zero, (sum, vertex) => sum + vertex) / clipped.Length;
                        if (FloorAt(area.Polygon, new(point, 0)) is null || !activity.Contains(new(point, 0))) continue;
                        largest = size;
                        selected = point;
                    }
                }
                if (selected is not { } xy || FloorAt(area.Polygon, new(xy, 0)) is not { } floor) continue;
                var destination = new Vector3(xy, floor);
                if (!activity.Contains(destination)) continue;
                // Native IDs are positive; the low word identifies an activity
                // polygon so separate islands within one NAV area remain distinct.
                long id = ((long)(uint)area.Id << 32) | (uint)region;
                candidates.Add(new(id, area.Id, destination));
            }
        }
        var ordered = candidates.OrderBy(candidate => Vector3.DistanceSquared(position, candidate.Position))
            .ThenBy(candidate => candidate.Id).ToArray();
        return RotateSearchCandidates(ordered, seed);
    }

    private static (Vector2 Min, Vector2 Max) BoundsOf(IEnumerable<Vector2> points)
    {
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        foreach (var point in points)
        { min = Vector2.Min(min, point); max = Vector2.Max(max, point); }
        return (min, max);
    }

    internal static IReadOnlyList<NavigationSearchCandidate> RotateSearchCandidates(
        IReadOnlyList<NavigationSearchCandidate> ordered, int seed)
    {
        if (ordered.Count == 0) return ordered;
        int offset = (int)((uint)seed % (uint)ordered.Count);
        return offset == 0 ? ordered : ordered.Skip(offset).Concat(ordered.Take(offset)).ToArray();
    }

    private static IEnumerable<Vector2[]> Triangulate(Vector2[] polygon)
    {
        if (polygon.Length < 3) yield break;
        float orientation = MathF.Sign(SignedArea(polygon));
        if (orientation == 0) yield break;
        var remaining = Enumerable.Range(0, polygon.Length).ToList();
        while (remaining.Count > 3)
        {
            bool removed = false;
            for (int i = 0; i < remaining.Count; i++)
            {
                var a = polygon[remaining[(i + remaining.Count - 1) % remaining.Count]];
                var b = polygon[remaining[i]];
                var c = polygon[remaining[(i + 1) % remaining.Count]];
                if (Cross(b - a, c - b) * orientation <= 0) continue;
                bool contains = remaining.Where((_, index) => index != i &&
                        index != (i + remaining.Count - 1) % remaining.Count && index != (i + 1) % remaining.Count)
                    .Any(index => Cross(b - a, polygon[index] - a) * orientation >= 0 &&
                        Cross(c - b, polygon[index] - b) * orientation >= 0 &&
                        Cross(a - c, polygon[index] - c) * orientation >= 0);
                if (contains) continue;
                yield return [a, b, c];
                remaining.RemoveAt(i);
                removed = true;
                break;
            }
            if (!removed) yield break;
        }
        yield return remaining.Select(index => polygon[index]).ToArray();
    }

    private static Vector2[] Clip(Vector2[] polygon, Vector2[] triangle)
    {
        float orientation = MathF.Sign(SignedArea(triangle));
        var result = polygon;
        for (int i = 0; i < triangle.Length && result.Length > 0; i++)
        {
            var a = triangle[i];
            var edge = triangle[(i + 1) % triangle.Length] - a;
            var output = new List<Vector2>();
            var previous = result[^1];
            float previousSide = Cross(edge, previous - a) * orientation;
            foreach (var point in result)
            {
                float side = Cross(edge, point - a) * orientation;
                if ((side >= 0) != (previousSide >= 0))
                    output.Add(Vector2.Lerp(previous, point, previousSide / (previousSide - side)));
                if (side >= 0) output.Add(point);
                previous = point;
                previousSide = side;
            }
            result = output.ToArray();
        }
        return result;
    }

    private static Vector2? CircleIntersectionPoint(Vector2[] polygon, Vector2 center, float radius)
    {
        var points = polygon.Where(point => Vector2.DistanceSquared(point, center) <= radius * radius).ToList();
        // The closest point on each NAV edge covers overlap even when the
        // circle contains no NAV vertex and its center is outside this polygon.
        for (int i = 0; i < polygon.Length; i++)
        {
            var a = polygon[i];
            var delta = polygon[(i + 1) % polygon.Length] - a;
            float length = delta.LengthSquared();
            if (length == 0) continue;
            float t = Math.Clamp(Vector2.Dot(center - a, delta) / length, 0, 1);
            var closest = a + delta * t;
            if (Vector2.DistanceSquared(closest, center) <= radius * radius)
            {
                points.Add(closest);
                var direction = closest - center;
                if (direction.LengthSquared() > 0)
                {
                    var onCircle = center + Vector2.Normalize(direction) * radius;
                    if (InsideConvex(polygon, onCircle)) points.Add(onCircle);
                }
            }
            float projection = Vector2.Dot(center - a, delta) / length;
            float discriminant = radius * radius / length - Vector2.DistanceSquared(a + delta * projection, center) / length;
            if (discriminant < 0) continue;
            float root = MathF.Sqrt(discriminant);
            foreach (float cut in new[] { projection - root, projection + root })
                if (cut is >= 0 and <= 1) points.Add(a + delta * cut);
        }
        // A circle fully inside a NAV polygon has no boundary intersections.
        if (InsideConvex(polygon, center)) points.Add(center);
        return points.Count == 0 ? null : points.Aggregate(Vector2.Zero, (sum, point) => sum + point) / points.Count;
    }

    private static bool InsideConvex(Vector2[] polygon, Vector2 point)
    {
        float orientation = MathF.Sign(SignedArea(polygon));
        return orientation != 0 && Enumerable.Range(0, polygon.Length)
            .All(i => Cross(polygon[(i + 1) % polygon.Length] - polygon[i], point - polygon[i]) * orientation >= 0);
    }

    private static float SignedArea(Vector2[] polygon)
    {
        float area = 0;
        for (int i = 0; i < polygon.Length; i++) area += Cross(polygon[i], polygon[(i + 1) % polygon.Length]);
        return area / 2;
    }

    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private int Node(Vector3 point)
    {
        if (Locate(point) is { } existing) return existing;
        int id = -_positions.Count - 1;
        _positions.Add(id, point);
        _edges.Add(id, []);
        return id;
    }

    private int? Locate(Vector3 point, bool nativeOnly = false, bool nearestFloor = false)
    {
        int? surface = null;
        float heightError = float.PositiveInfinity;
        foreach (var area in _areas)
        {
            var (min, max) = area.Bounds;
            if (nearestFloor && (point.X < min.X - .25f || point.X > max.X + .25f ||
                point.Y < min.Y - .25f || point.Y > max.Y + .25f)) continue;
            if (FloorAt(area.Polygon, point) is not { } z) continue;
            float difference = MathF.Abs(point.Z - z);
            if (difference > 12 || difference >= heightError) continue;
            if (!nearestFloor || difference == 0) return area.Id;
            heightError = difference;
            surface = area.Id;
        }
        if (surface.HasValue) return surface;
        if (!nativeOnly)
            foreach (var (id, position) in _positions)
                if (id < 0 && SearchReturn.Near(point, position, 16, 8)) return id;
        int? closest = null;
        float best = 48 * 48;
        foreach (var area in _areas)
            for (int i = 0; i < area.Polygon.Length; i++)
            {
                var a = area.Polygon[i];
                var delta = area.Polygon[(i + 1) % area.Polygon.Length] - a;
                float length = delta.X * delta.X + delta.Y * delta.Y;
                float t = length > .001f ? Math.Clamp(((point.X - a.X) * delta.X + (point.Y - a.Y) * delta.Y) / length, 0, 1) : 0;
                var onEdge = a + delta * t;
                float distance = (onEdge.X - point.X) * (onEdge.X - point.X) + (onEdge.Y - point.Y) * (onEdge.Y - point.Y);
                if (MathF.Abs(point.Z - onEdge.Z) > 12 || distance >= best) continue;
                best = distance;
                closest = area.Id;
            }
        return closest;
    }

    private static float? FloorAt(Vector3[] polygon, Vector3 point)
    {
        var a = polygon[0];
        for (int i = 1; i + 1 < polygon.Length; i++)
        {
            var u = polygon[i] - a;
            var v = polygon[i + 1] - a;
            var p = point - a;
            float determinant = u.X * v.Y - u.Y * v.X;
            if (MathF.Abs(determinant) < .001f) continue;
            float x = (p.X * v.Y - p.Y * v.X) / determinant;
            float y = (u.X * p.Y - u.Y * p.X) / determinant;
            if (x >= -.001f && y >= -.001f && x + y <= 1.001f) return a.Z + x * u.Z + y * v.Z;
        }
        return null;
    }

    private static Vector3 Point(JsonElement xyz) => new(xyz[0].GetSingle(), xyz[1].GetSingle(), xyz[2].GetSingle());

    private static Vector3 Inset(Vector3 point, Vector3 center, float distance)
    {
        float length = Vector2.Distance(new(point.X, point.Y), new(center.X, center.Y));
        return Vector3.Lerp(point, center, length > .001f ? MathF.Min(distance / length, .85f) : 0);
    }

    private static (Vector3 From, Vector3 To) Boundary(Vector3[] from, Vector3[] to)
    {
        var best = (From: from[0], To: to[0]);
        float cost = float.PositiveInfinity;
        void Compare(Vector3 p, Vector3 a, Vector3 b, bool reverse)
        {
            var edge = b - a;
            float length = edge.X * edge.X + edge.Y * edge.Y;
            float t = length > .001f ? Math.Clamp(((p.X - a.X) * edge.X + (p.Y - a.Y) * edge.Y) / length, 0, 1) : 0;
            var q = a + edge * t;
            var delta = q - p;
            float next = delta.X * delta.X + delta.Y * delta.Y + MathF.Abs(delta.Z) * .001f;
            if (next >= cost) return;
            cost = next;
            best = reverse ? (q, p) : (p, q);
        }
        foreach (var point in from)
            for (int i = 0; i < to.Length; i++) Compare(point, to[i], to[(i + 1) % to.Length], false);
        foreach (var point in to)
            for (int i = 0; i < from.Length; i++) Compare(point, from[i], from[(i + 1) % from.Length], true);
        return best;
    }
}
