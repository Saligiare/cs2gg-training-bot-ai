using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace CS2GGTrainingAim;

internal enum TrainingCombatWeapon { Unspecified, Knife, Rifle }

// A data-only handoff. Training publishes the room/lifetime; the Smarter task
// module chooses search destinations and owns their native execution.
internal sealed record TrainingSearchScope(string Key, string Map, nint Pawn,
    Vector3 Spawn, IReadOnlyList<Vector2[]> Polygons, TrainingCombatWeapon Weapon = TrainingCombatWeapon.Unspecified,
    int Difficulty = 1)
{
    public TrainingMovementArea Area => new(Spawn, Polygons);

    public string Encode() => JsonSerializer.Serialize(new
    {
        schema = 1, key = Key, map = Map, pawn = Pawn.ToString("x", CultureInfo.InvariantCulture),
        spawn = new[] { Spawn.X, Spawn.Y, Spawn.Z },
        polygons = Polygons.Select(p => p.Select(v => new[] { v.X, v.Y }).ToArray()).ToArray(),
        weapon = Weapon switch { TrainingCombatWeapon.Knife => "knife", TrainingCombatWeapon.Rifle => "rifle", _ => null },
        difficulty = Difficulty
    });

    public static TrainingSearchScope? Decode(string? text)
    {
        if (text is null || text.Length > 32768) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.GetProperty("schema").GetInt32() != 1) return null;
            string key = root.GetProperty("key").GetString()!, map = root.GetProperty("map").GetString()!;
            if (string.IsNullOrEmpty(key) || key.Length > 512 || string.IsNullOrEmpty(map) || map.Length > 128 ||
                !long.TryParse(root.GetProperty("pawn").GetString(), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out long pawn) || pawn <= 0) return null;
            var spawn = root.GetProperty("spawn");
            if (spawn.GetArrayLength() != 3) return null;
            Vector3 position = new(Number(spawn[0]), Number(spawn[1]), Number(spawn[2]));
            var polygons = new List<Vector2[]>();
            foreach (var polygon in root.GetProperty("polygons").EnumerateArray())
            {
                if (polygons.Count >= 32 || polygon.GetArrayLength() is < 3 or > 12) return null;
                var points = polygon.EnumerateArray().Select(p =>
                {
                    if (p.GetArrayLength() != 2) throw new FormatException();
                    return new Vector2(Number(p[0]), Number(p[1]));
                }).ToArray();
                polygons.Add(points);
            }
            var weapon = root.TryGetProperty("weapon", out var mode) ? mode.GetString() switch
            {
                "knife" => TrainingCombatWeapon.Knife,
                "rifle" => TrainingCombatWeapon.Rifle,
                null => TrainingCombatWeapon.Unspecified,
                _ => throw new FormatException()
            } : TrainingCombatWeapon.Unspecified;
            int difficulty = root.TryGetProperty("difficulty", out var tier) ? tier.GetInt32() : 1;
            if (difficulty is < 0 or > 3) return null;
            var result = new TrainingSearchScope(key, map, (nint)pawn, position, polygons, weapon, difficulty);
            return result.Area.Contains(position) ? result : null;
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or OverflowException or ArgumentOutOfRangeException) { return null; }
    }

    private static float Number(JsonElement value)
    {
        float number = value.GetSingle();
        return float.IsFinite(number) && MathF.Abs(number) <= 32768 ? number : throw new FormatException();
    }
}
