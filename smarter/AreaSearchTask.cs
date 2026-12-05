using System.Numerics;
using CS2GGTrainingAim;

namespace BotState;

internal enum NativeTaskFeedback { None, Pending, Following, Arrived, Failed, Interrupted }

// Destination policy, not a movement simulator. Native route completion/failure
// advances the search; a surviving command alone is never called progress.
internal sealed class AreaSearchTask
{
    private const long InitialSpawnId = long.MinValue;
    internal const float RouteRetryDelay = 2f;
    private readonly HashSet<long> _visited = [];
    private readonly Dictionary<long,float> _failedUntil = [];
    private bool _initialSpawnResolved;
    public NavigationSearchCandidate? Current { get; private set; }
    public bool Blocked { get; private set; }

    public NavigationSearchCandidate? Update(Vector3 position,
        IReadOnlyList<NavigationSearchCandidate> candidates, NativeTaskFeedback feedback, Vector3? initialSpawn = null,
        bool repeat = true, float now = 0)
    {
        bool Available(long id) => !_failedUntil.TryGetValue(id, out float retryAt) || now >= retryAt;
        if (Current is { } assigned)
        {
            bool spawn = assigned.Id == InitialSpawnId;
            bool stillRelevant = spawn ? initialSpawn.HasValue :
                (_initialSpawnResolved || !initialSpawn.HasValue || _failedUntil.ContainsKey(InitialSpawnId)) &&
                candidates.Any(candidate => candidate.Id == assigned.Id);
            if (!stillRelevant)
                Current = null;
            else if (feedback == NativeTaskFeedback.Failed)
            {
                _failedUntil[assigned.Id] = now + RouteRetryDelay;
                Current = null;
            }
            else if (feedback == NativeTaskFeedback.Arrived || SearchReturn.Near(position, assigned.Position, 24, 24))
            {
                _visited.Add(assigned.Id);
                _initialSpawnResolved |= spawn;
                Current = null;
            }
            else return assigned; // Includes Pending and an interrupted task to rebind.
        }
        if (!_initialSpawnResolved && initialSpawn is { } destination && Available(InitialSpawnId))
        {
            if (!SearchReturn.Near(position, destination, 24, 24))
            {
                Blocked = false;
                return Current = new(InitialSpawnId, 0, destination);
            }
            _initialSpawnResolved = true;
        }

        var usable = candidates.Where(c => Available(c.Id)).ToArray();
        if (usable.Length == 0) { Blocked = true; return null; }
        Blocked = false;
        var remaining = usable.Where(c => !_visited.Contains(c.Id) && !SearchReturn.Near(position, c.Position, 24, 24)).ToArray();
        if (remaining.Length == 0)
        {
            if (!repeat) { Blocked = true; return null; }
            _visited.Clear();
            remaining = usable.Where(c => !SearchReturn.Near(position, c.Position, 24, 24)).ToArray();
        }
        // A tiny region with only a current-position destination is already
        // searched. Keep the destination in the room; don't fall into map Hunt.
        Current = remaining.Length > 0 ? remaining[0] : usable[0];
        return Current;
    }

    public void ResumeAfterEncounter()
    {
        Current = null;
        _visited.Clear();
        _failedUntil.Clear();
        Blocked = false;
    }

    public void RestartSearch()
    {
        _initialSpawnResolved = false;
        ResumeAfterEncounter();
    }
}
