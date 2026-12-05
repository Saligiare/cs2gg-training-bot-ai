using System.Globalization;
using System.Numerics;

namespace CS2GGTrainingAim;

// XY footprints only. Z belongs to support/collision checks, never to the room boundary.
internal sealed class TrainingMovementArea(Vector3 spawn, IReadOnlyList<Vector2[]> polygons)
{
    public const float DefaultRadius = 384;
    public Vector3 Spawn => spawn;
    public IReadOnlyList<Vector2[]> Polygons => polygons;

    public bool Contains(Vector3 point)
    {
        var p = new Vector2(point.X, point.Y);
        if (polygons.Count == 0) return Vector2.DistanceSquared(p, new(spawn.X, spawn.Y)) <= DefaultRadius * DefaultRadius;
        return polygons.Any(polygon => Inside(polygon, p));
    }

    public bool ContainsWithMargin(Vector3 point, float margin)
    {
        var p = new Vector2(point.X, point.Y);
        if (polygons.Count == 0)
        {
            float radius = MathF.Max(0, DefaultRadius - margin);
            return Vector2.DistanceSquared(p, new(spawn.X, spawn.Y)) <= radius * radius;
        }
        float minimum = margin * margin;
        foreach (var polygon in polygons)
        {
            if (!Inside(polygon, p)) continue;
            bool clear = true;
            for (int i = 0; i < polygon.Length; i++)
            {
                var a = polygon[i];
                var edge = polygon[(i + 1) % polygon.Length] - a;
                float length = edge.LengthSquared();
                if (length == 0) continue;
                var closest = a + edge * Math.Clamp(Vector2.Dot(p - a, edge) / length, 0, 1);
                if (Vector2.DistanceSquared(p, closest) >= minimum) continue;
                clear = false;
                break;
            }
            if (clear) return true;
        }
        return false;
    }

    public float? FirstEntryFraction(Vector3 from, Vector3 to)
    {
        if (Contains(from)) return 0;
        var start = new Vector2(from.X, from.Y);
        var travel = new Vector2(to.X - from.X, to.Y - from.Y);
        if (polygons.Count == 0)
        {
            float lengthSquared = travel.LengthSquared();
            if (lengthSquared == 0) return null;
            var offset = start - new Vector2(spawn.X, spawn.Y);
            float along = Vector2.Dot(offset, travel);
            float discriminant = along * along - lengthSquared * (offset.LengthSquared() - DefaultRadius * DefaultRadius);
            if (discriminant < 0) return null;
            float entry = (-along - MathF.Sqrt(discriminant)) / lengthSquared;
            return entry is >= 0 and <= 1 ? entry : null;
        }

        float first = float.PositiveInfinity;
        foreach (var polygon in polygons)
            for (int i = 0; i < polygon.Length; i++)
            {
                var edgeStart = polygon[i];
                var edge = polygon[(i + 1) % polygon.Length] - edgeStart;
                float determinant = Cross(travel, edge);
                if (MathF.Abs(determinant) < 1e-6f) continue;
                var delta = edgeStart - start;
                float t = Cross(delta, edge) / determinant;
                float u = Cross(delta, travel) / determinant;
                if (t is >= 0 and <= 1 && u is >= 0 and <= 1) first = MathF.Min(first, t);
            }
        return float.IsFinite(first) ? first : null;
    }

    public bool ContainsSegment(Vector3 from, Vector3 to)
    {
        if (!Contains(from) || !Contains(to)) return false;
        if (polygons.Count == 0) return true; // A circle is convex.
        var a = new Vector2(from.X, from.Y);
        var d = new Vector2(to.X - from.X, to.Y - from.Y);
        var cuts = new List<float> { 0, 1 };
        foreach (var polygon in polygons)
            for (int i = 0; i < polygon.Length; i++)
            {
                var b = polygon[i];
                var e = polygon[(i + 1) % polygon.Length] - b;
                float determinant = Cross(d, e);
                if (MathF.Abs(determinant) < 1e-6f) continue;
                float t = Cross(b - a, e) / determinant, u = Cross(b - a, d) / determinant;
                if (t is > 0 and < 1 && u is >= 0 and <= 1) cuts.Add(t);
            }
        cuts.Sort();
        for (int i = 1; i < cuts.Count; i++)
            if (!Contains(Vector3.Lerp(from, to, (cuts[i - 1] + cuts[i]) / 2))) return false;
        return true;
    }

    public bool ContainsJump(PlatformJump jump)
    {
        if (!ContainsSegment(jump.Entry ?? jump.Takeoff, jump.Takeoff)) return false;
        var points = jump.Flight is { Count: > 1 } flight ? flight : new[] { jump.Takeoff, jump.Landing };
        for (int i = 1; i < points.Count; i++)
            if (!ContainsSegment(points[i - 1], points[i])) return false;
        return Contains(jump.Landing);
    }

    public bool ContainsPath(Vector3 from, IReadOnlyList<Vector3>? points)
    {
        if (points is null) return false;
        foreach (var point in points)
        {
            if (!ContainsSegment(from, point)) return false;
            from = point;
        }
        return true;
    }

    public static Vector2[]? ParsePolygon(string encoded)
    {
        var fields = encoded.Split(',');
        if (fields.Length is < 6 or > 24 || fields.Length % 2 != 0) return null;
        var points = new Vector2[fields.Length / 2];
        for (int i = 0; i < points.Length; i++)
        {
            if (!float.TryParse(fields[i * 2], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(fields[i * 2 + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
                !float.IsFinite(x) || !float.IsFinite(y) || MathF.Abs(x) > 32768 || MathF.Abs(y) > 32768) return null;
            points[i] = new(x, y);
        }
        return points;
    }

    private static bool Inside(Vector2[] polygon, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = polygon.Length - 1; i < polygon.Length; j = i++)
        {
            var a = polygon[j]; var b = polygon[i];
            if (MathF.Abs(Cross(b - a, p - a)) < 1e-4f && Vector2.Dot(p - a, p - b) <= 0) return true;
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
}

internal enum NavigationStatus { Walk, Jump, NoRoute, NativeGoal, Pending, LocalGroundGoal }
internal sealed record NavigationPlan(NavigationStatus Status, IReadOnlyList<Vector3> GroundPath,
    PlatformJump? Jump = null, string? Reason = null, bool DirectWalkTail = false)
{
    public static NavigationPlan Unavailable(string reason) => new(NavigationStatus.NoRoute, [], Reason: reason);
    // A request to the live engine, not a claim that an offline route exists.
    public static NavigationPlan NativeGroundGoal(Vector3 target) => new(NavigationStatus.NativeGoal, [target]);
    public Vector3? NextWaypoint(Vector3 position)
    {
        if (Status == NavigationStatus.NoRoute || GroundPath.Count == 0) return null;
        for (int i = 0; i < GroundPath.Count; i++)
        {
            if (!SearchReturn.Near(position, GroundPath[i], i == GroundPath.Count - 1 && Jump is not null ? 10 : 24, 16))
                return GroundPath[i];
        }
        return GroundPath[^1];
    }
}
