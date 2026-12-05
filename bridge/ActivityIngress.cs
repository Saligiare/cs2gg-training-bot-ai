using System.Numerics;

namespace CS2GGTrainingAim;

internal enum ActivityIngressState { Initialized, Approaching, OutsideContact, Released }

internal readonly record struct ActivityIngressDecision(
    bool Navigate = false, bool ShouldRelease = false, bool CancelOwnedGoal = false,
    bool OutsideContact = false, bool Resumed = false, bool EnteredAfterContact = false);

// One instance belongs to one pawn lifetime. Training supplies only the
// approach to the authored XY activity area. A sighting can interrupt ingress
// before entry. Once in the area, reacquire only after leaving without sight.
internal sealed class ActivityIngress(TrainingMovementArea area)
{
    private const float ProgressTimeout = 2.75f;
    private const float CorridorFirstDistance = 480;
    private bool _issuedGoal;
    private float _progressAt;
    private float _bestDistance = float.PositiveInfinity;
    private Vector3? _waypoint;
    private int _pathIndex = -1;
    private readonly HashSet<Vector3> _failedGoals = [];
    private NavigationIngressGoal? _route;
    private bool _usingCheckpoint;
    private int _nextCheckpoint;
    private float _remainingDistance;
    private bool HasNextCheckpoint => _route?.Corridor is { } corridor && _nextCheckpoint < corridor.Count;
    public float ExpectedDistance => _remainingDistance;
    public bool ShouldMeasureRoute { get; private set; }
    public Vector3 Goal { get; private set; } = area.Spawn;
    public bool HasSelectedGoal { get; private set; }
    public ActivityIngressState State { get; private set; } = ActivityIngressState.Initialized;
    public bool HasIssuedGoal => _issuedGoal;
    public bool Released => State is ActivityIngressState.OutsideContact or ActivityIngressState.Released;
    public bool OwnsMovement => !Released;

    public bool StillInArea(Vector3 position) => State == ActivityIngressState.Released && area.Contains(position);

    public ActivityIngressDecision Update(Vector3 position, bool paused, bool ownsIssuedGoal, bool seesPlayer = false,
        bool canResume = true, bool hasDirectedMovement = false)
    {
        if (paused || StillInArea(position)) return default;
        bool inside = area.Contains(position);
        if (Released)
        {
            if (inside && canResume) { State = ActivityIngressState.Released; return new(EnteredAfterContact: true); }
            if (seesPlayer || hasDirectedMovement || !canResume) return default;

            // The pawn moved during pursuit. Select a fresh route from its
            // current position and never restore the interrupted assignment.
            State = ActivityIngressState.Approaching;
            HasSelectedGoal = _issuedGoal = _usingCheckpoint = ShouldMeasureRoute = false;
            _failedGoals.Clear();
            _route = null;
            Goal = area.Spawn;
            ResetProgress();
            return new(Navigate: true, Resumed: true);
        }
        if (inside || seesPlayer)
            return new(ShouldRelease: true, CancelOwnedGoal: _issuedGoal && ownsIssuedGoal, OutsideContact: !inside);

        State = ActivityIngressState.Approaching;
        return new(Navigate: true);
    }

    // Publish the handoff only after retiring the exact goal we still own.
    public void CompleteRelease(bool outsideContact = false) =>
        State = outsideContact ? ActivityIngressState.OutsideContact : ActivityIngressState.Released;

    public bool RouteStalled(Vector3 position, (int Index, Vector3? Position) path, float now)
    {
        if (!_usingCheckpoint && path.Index >= 0 && path.Index < _pathIndex)
            ShouldMeasureRoute = HasNextCheckpoint;
        var point = path.Position ?? Goal;
        float distance = Vector3.Distance(position, point);
        bool advanced = _waypoint is null || path.Index >= 0 && _pathIndex >= 0 &&
            (path.Index > _pathIndex || !SearchReturn.Near(_waypoint.Value, point, 24, 16));
        if (advanced || distance + 8 < _bestDistance)
        {
            _waypoint = point;
            _bestDistance = distance;
            _progressAt = now;
        }
        if (path.Index >= 0) _pathIndex = path.Index;
        return now - _progressAt >= ProgressTimeout;
    }

    public NavigationIngressGoal? SelectGoal(Func<IReadOnlySet<Vector3>, NavigationIngressGoal?> shortest, bool retry)
    {
        if (retry) _failedGoals.Add(_route?.Position ?? Goal);
        var route = shortest(_failedGoals);
        if (!route.HasValue && _failedGoals.Count > 0)
        {
            _failedGoals.Clear();
            route = shortest(_failedGoals);
        }
        _route = route;
        _nextCheckpoint = 0;
        _remainingDistance = route?.Distance ?? 0;
        _usingCheckpoint = false;
        Goal = route?.Position ?? area.Spawn;
        ShouldMeasureRoute = HasNextCheckpoint;
        HasSelectedGoal = true;
        _issuedGoal = false;
        ResetProgress();
        // Preserve the first segment of a long directed corridor. Subsequent
        // checkpoints are only needed if the engine's actual route detours.
        if (_remainingDistance >= CorridorFirstDistance && HasNextCheckpoint) UseNextCheckpoint();
        return route;
    }

    public bool TryUseCheckpoint(float nativeDistance)
    {
        if (!ShouldMeasureRoute) return false;
        ShouldMeasureRoute = false;
        if (nativeDistance <= _remainingDistance + MathF.Max(192, _remainingDistance * .25f)) return false;
        UseNextCheckpoint();
        return true;
    }

    public void SkipPassedCheckpoints(Vector3 position)
    {
        while (HasNextCheckpoint)
        {
            var route = _route!.Value;
            var corridor = route.Corridor!;
            var checkpoint = corridor[_nextCheckpoint];
            var next = _nextCheckpoint + 1 < corridor.Count ? corridor[_nextCheckpoint + 1].Position : route.Position;
            var segment = next - checkpoint.Position;
            float along = Vector3.Dot(position - checkpoint.Position, segment);
            var projection = checkpoint.Position + segment * Math.Clamp(along / MathF.Max(1, segment.LengthSquared()), 0, 1);
            if (!SearchReturn.Near(position, checkpoint.Position, 24, 24) &&
                (along <= 0 || !SearchReturn.Near(position, projection, 72, 24))) break;
            _nextCheckpoint++;
            _remainingDistance = checkpoint.RemainingDistance;
        }
        if (!HasNextCheckpoint) ShouldMeasureRoute = false;
    }

    private void UseNextCheckpoint()
    {
        var checkpoint = _route!.Value.Corridor![_nextCheckpoint++];
        _usingCheckpoint = true;
        ShouldMeasureRoute = false;
        Goal = checkpoint.Position;
        _remainingDistance = checkpoint.RemainingDistance;
        _issuedGoal = false;
        ResetProgress();
    }

    public bool TryFinishCheckpoint(Vector3 position)
    {
        if (!_usingCheckpoint || !SearchReturn.Near(position, Goal, 24, 24)) return false;
        _usingCheckpoint = false;
        Goal = _route!.Value.Position;
        ShouldMeasureRoute = HasNextCheckpoint;
        _issuedGoal = false;
        ResetProgress();
        return true;
    }

    public void ResetProgress()
    {
        _waypoint = null;
        _pathIndex = -1;
        _bestDistance = float.PositiveInfinity;
    }

    // Called after the native MoveTo request has actually been issued.
    public void MarkGoalIssued()
    {
        if (State != ActivityIngressState.Approaching) return;
        _issuedGoal = true;
        ShouldMeasureRoute = !_usingCheckpoint && HasNextCheckpoint;
    }
}
