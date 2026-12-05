using System.Numerics;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Commands;

namespace CS2GGTrainingAim;

public sealed partial class TrainingAimPlugin
{
    private void Opening(CCSPlayerController? caller, CommandInfo command)
    {
        if (!ServerCommand(caller, command, 9) || command.GetArg(1) != _ready || !Token(_ready) ||
            !Token(command.GetArg(2)) || command.GetArg(3) != Server.MapName ||
            !Coordinate(command.GetArg(4), out var x) || !Coordinate(command.GetArg(5), out var y) ||
            !Coordinate(command.GetArg(6), out var z) || !int.TryParse(command.GetArg(7), out int areaCount) ||
            areaCount is < 0 or > 32) return;

        string epoch = command.GetArg(2);
        if (areaCount > 0 && (_regionNonce != _ready || _regionEpoch != epoch || _regions.Count != areaCount ||
            Enumerable.Range(0, areaCount).Any(index => !_regions.ContainsKey(index)))) return;

        string payload = command.GetArg(8);
        if (payload.Length > 640) return;
        var coordinates = payload.Split(',');
        if (coordinates.Length is < 3 or > 60 || coordinates.Length % 3 != 0) return;
        var starts = new Vector3[coordinates.Length / 3];
        for (int i = 0; i < starts.Length; i++)
        {
            if (!Coordinate(coordinates[3 * i], out float sx) || !Coordinate(coordinates[3 * i + 1], out float sy) ||
                !Coordinate(coordinates[3 * i + 2], out float sz)) return;
            starts[i] = new(sx, sy, sz);
        }

        Vector3 spawn = new(x, y, z);
        var area = new TrainingMovementArea(spawn, Enumerable.Range(0, areaCount).Select(index => _regions[index]).ToArray());
        var navigation = PlatformJumpCatalog.GroundNavigation(Server.MapName);
        if (!area.Contains(spawn)) return;
        NavigationIngressEntrances? entrances = null;
        var lanes = new List<Vector3>(4);
        foreach (var start in starts)
        {
            // Bots placed inside the region have no ingress route. Their saved
            // spawn still supplies a direction cue, as does a disconnected start.
            var point = start;
            var travel = spawn - start;
            if (areaCount > 0 && navigation is not null && !area.Contains(start))
            {
                entrances ??= NavigationIngressEntrances.From(area, navigation.GetSearchCandidates(area, spawn, 0));
                if (navigation.FindShortestIngress(start, entrances, null) is { } route && area.Contains(route.Position))
                {
                    point = route.Position;
                    travel = point - (route.Checkpoint ?? start);
                }
            }
            if (lanes.Any(previous => SearchReturn.Near(previous, point, 64, 32))) continue;
            Vector2 direction = new(travel.X, travel.Y);
            if (direction.LengthSquared() < 1) continue;
            direction = Vector2.Normalize(direction);
            lanes.Add(point);
            Server.ExecuteCommand(FormattableString.Invariant(
                $"cs2gg_aim_opening_lane {_ready} {epoch} {point.X:F2} {point.Y:F2} {point.Z:F2} {direction.X:F4} {direction.Y:F4}"));
            if (lanes.Count == 4) break;
        }
    }
}
