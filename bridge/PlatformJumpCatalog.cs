using System.IO.Compression;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;

namespace CS2GGTrainingAim;

internal sealed record PlatformJumpMap(
    IReadOnlyList<PlatformJump> Jumps, IReadOnlyList<Vector3> Checkpoints,
    int NavCandidates = 0, int DemoSamples = 0, int AuthoredTrials = 0, ParkourNavigation? Navigation = null)
{
    public PlatformJump[] AtLanding(Vector3 player) => Jumps
        .Where(jump => jump.WithinPresetLanding(player))
        .OrderBy(jump => jump.Priority)
        .ThenBy(jump => Vector3.DistanceSquared(jump.Landing, player))
        .ToArray();

    public IEnumerable<Vector3> NearbyCheckpoints(Vector3 bot, Vector3 player) => Checkpoints
        .Where(point => point.Z <= player.Z - 12 && SearchReturn.Near(point, player, 192, 112) &&
            SearchReturn.Near(point, bot, 768, 64) && !SearchReturn.Near(point, bot, 24, 12))
        .OrderBy(point => Vector3.DistanceSquared(point, player));
}

internal static class PlatformJumpCatalog
{
    private static readonly PlatformJumpMap Empty = new([], []);
    private static readonly ConcurrentDictionary<string, Lazy<PlatformJumpMap>> Maps = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, Lazy<ParkourNavigation?>> GroundMaps = new(StringComparer.Ordinal);

    public static PlatformJumpMap ForMap(string map) => Maps.GetOrAdd(map, static name => new(() => LoadMap(name))).Value;
    public static ParkourNavigation? GroundNavigation(string map) =>
        GroundMaps.GetOrAdd(map, static name => new(() => LoadGroundNavigation(name))).Value;

    private static ParkourNavigation? LoadGroundNavigation(string map)
    {
        using var meshes = OpenData("navigation-meshes.json.gz");
        if (!meshes.RootElement.TryGetProperty(map, out var rows)) return null;
        using var ladders = OpenData("navigation-ladders.json.gz");
        return new ParkourNavigation(rows, [], ladders.RootElement.GetProperty(map), groundOnly: true);
    }

    private static PlatformJumpMap LoadMap(string name)
    {
        using var coordinates = OpenData("cs2-parkour-coordinates.json.gz");
        var root = coordinates.RootElement;
        if (name == "m1xermapv1")
            return new([], Rows(root.GetProperty("m1xerLocalMarkers"), "markers").Select(row => Point(row, "xyz")).ToArray());
        bool workshopMap = name.StartsWith("movement_", StringComparison.Ordinal);
        string source = workshopMap ? "de_" + name["movement_".Length..] : name;
        if (!root.GetProperty("maps").TryGetProperty(source, out var value)) return Empty;

        var workshop = value.GetProperty("workshop");
        var checkpoints = Rows(workshop, "checkpoints").Select(row => Point(row, "xyz")).ToArray();
        if (workshopMap) return new([], checkpoints);
        using var screening = OpenData("cs2-bot-jump-offline-screening.json.gz");
        using var meshes = OpenData("navigation-meshes.json.gz");
        using var ladders = OpenData("navigation-ladders.json.gz");
        var checkedJumps = screening.RootElement.GetProperty("maps").GetProperty(name).GetProperty("selected").EnumerateArray()
            .Where(row => row.GetProperty("status").GetString() == "static_geometry_pass").ToDictionary(Id);
        var nav = Rows(value, "candidateTransitions").Select(ReadNav).ToArray();
        var demo = value.TryGetProperty("demoSamples", out var demos)
            ? Rows(demos, "jumps").Select(row => ReadDemo(row, checkedJumps.GetValueOrDefault(Id(row)))).ToArray() : [];
        var trials = Rows(value, "authoredTrials");
        var authored = trials.SelectMany(ReadTrial).ToArray();
        bool sharedFrame = workshop.GetProperty("alignment").GetString() == "shared_anchor_coordinate_frame";
        PlatformJump[] jumps = [.. demo, .. authored, .. nav];
        return new(jumps, sharedFrame ? checkpoints : [], nav.Length, demo.Length, trials.Length,
            new ParkourNavigation(meshes.RootElement.GetProperty(name), jumps, ladders.RootElement.GetProperty(name)));
    }

    private static JsonDocument OpenData(string name)
    {
        using var data = typeof(PlatformJumpCatalog).Assembly.GetManifestResourceStream("Parkour." + name)
            ?? throw new InvalidDataException($"Missing parkour data {name}.");
        using var stream = new GZipStream(data, CompressionMode.Decompress);
        return JsonDocument.Parse(stream);
    }

    private static PlatformJump ReadDemo(JsonElement row, JsonElement checkedJump)
    {
        var start = row.GetProperty("start");
        var takeoff = Point(start, "xyz");
        var landing = Point(row.GetProperty("landing"), "xyz");
        var samples = Rows(row, "samples");
        var firstAir = samples[1];
        var runup = Rows(row, "runup");
        var previousGround = runup.LastOrDefault(frame => Tick(frame) == Tick(start) - 1 && Ground(frame) == true);
        // The first airborne displacement includes the jump/air command. It
        // cannot describe the momentum that the grounded run-up must reach.
        var velocity = previousGround.ValueKind == JsonValueKind.Undefined ? Vector2.Zero :
            XY(takeoff - Point(previousGround, "xyz")) * 64;
        string id = Id(row);
        var verified = checkedJump.ValueKind != JsonValueKind.Undefined;
        Vector3? entry = verified ? Point(checkedJump, "entry") : null;
        if (id == "mirage-demo-068")
        {
            id = "mirage-b-truck-side";
            entry = Point(runup[0], "xyz");
        }

        var jump = new PlatformJump(takeoff, landing, velocity, entry, id,
            samples.Select(frame => Point(frame, "xyz")).ToArray(), id == "mirage-b-truck-side" ? 0 : verified ? 1 : 2);
        // Contiguous positions do not prove that the DEMO exposed input.
        // Several source demos have zero masks throughout, even while the
        // observed pawn crouches and turns. Such clips remain position guides.
        // An explicit movement/stance/jump observation establishes input
        // evidence; zero masks WITHIN that clip then retain real coasting.
        const CounterStrikeSharp.API.PlayerButtons controlEvidence = CounterStrikeSharp.API.PlayerButtons.Forward |
            CounterStrikeSharp.API.PlayerButtons.Back | CounterStrikeSharp.API.PlayerButtons.Moveleft |
            CounterStrikeSharp.API.PlayerButtons.Moveright | CounterStrikeSharp.API.PlayerButtons.Jump |
            CounterStrikeSharp.API.PlayerButtons.Duck | CounterStrikeSharp.API.PlayerButtons.Speed |
            CounterStrikeSharp.API.PlayerButtons.Walk | CounterStrikeSharp.API.PlayerButtons.Run;
        bool hasControls = samples.Any(frame =>
            (frame.GetProperty("buttons").GetUInt64() & (ulong)controlEvidence) != 0);
        if (hasControls && samples.Zip(samples.Skip(1)).All(pair => Tick(pair.Second) == Tick(pair.First) + 1))
            jump = jump with { Controls = samples.Skip(1).Select(frame => ReadControl(frame, Tick(firstAir))).ToArray() };
        string? rejection = Ground(start) != true || Ground(samples[^1]) != true ? "unproven_ground_endpoints" :
            Duck(start) ? "unsupported_grounded_crouch" :
            samples.Skip(1).SkipLast(1).Any(frame => Ground(frame) != false) ? "not_a_single_grounded_hop" :
            !Consecutive(samples) ? "noncontiguous_demo_clock" :
            !FitsStandardHop(samples, Tick(start), takeoff.Z, Duck(start), 1f / 64, false) ? "unsupported_vertical_motion" :
            previousGround.ValueKind == JsonValueKind.Undefined ? "missing_ground_launch_velocity" : null;
        var motion = Motion(hasControls ? "demo-recorded-input" : "demo-position-estimate", samples,
            Tick(start), rejection, 1f / 64);
        jump = jump with { Motion = motion, EstimateMotion = rejection is null && jump.Controls is null,
            Observations = runup.Where(frame => Tick(frame) < Tick(start)).Concat(samples).Select(Observe).ToArray() };
        return WithRunup(jump, runup.Where(frame => Ground(frame) == true)
            .Select(frame => Point(frame, "xyz")));
    }

    private static JumpControlFrame ReadControl(JsonElement frame, int firstTick)
    {
        var buttons = (CounterStrikeSharp.API.PlayerButtons)frame.GetProperty("buttons").GetUInt64();
        float forward = (buttons.HasFlag(CounterStrikeSharp.API.PlayerButtons.Forward) ? 1 : 0) -
            (buttons.HasFlag(CounterStrikeSharp.API.PlayerButtons.Back) ? 1 : 0);
        float left = (buttons.HasFlag(CounterStrikeSharp.API.PlayerButtons.Moveleft) ? 1 : 0) -
            (buttons.HasFlag(CounterStrikeSharp.API.PlayerButtons.Moveright) ? 1 : 0);
        float yaw = frame.GetProperty("yaw").GetSingle() * MathF.PI / 180;
        var world = new Vector2(MathF.Cos(yaw) * forward - MathF.Sin(yaw) * left,
            MathF.Sin(yaw) * forward + MathF.Cos(yaw) * left);
        if (world.LengthSquared() > 1) world = Vector2.Normalize(world);
        return new((Tick(frame) - firstTick) / 64f, world, buttons.HasFlag(CounterStrikeSharp.API.PlayerButtons.Duck),
            (ulong)(buttons & (CounterStrikeSharp.API.PlayerButtons.Speed | CounterStrikeSharp.API.PlayerButtons.Walk |
                CounterStrikeSharp.API.PlayerButtons.Run)));
    }

    private static IEnumerable<PlatformJump> ReadTrial(JsonElement trial)
    {
        var frames = Rows(trial, "samples");
        for (int i = 1; i < frames.Length; i++)
        {
            if (MathF.Abs(Point(frames[i - 1], "velocity").Z) > 1 || Point(frames[i], "velocity").Z <= 100)
                continue;
            int firstAir = i;
            // Author records have no on-ground flag. A single vz=0 can be
            // the airborne apex. Require a subsequent settled sample at the
            // same height; runtime support/collision validation still applies.
            bool Settled(int index) => index + 1 < frames.Length &&
                MathF.Abs(Point(frames[index], "velocity").Z) <= 1 &&
                MathF.Abs(Point(frames[index + 1], "velocity").Z) <= 1 &&
                MathF.Abs(Point(frames[index + 1], "xyz").Z - Point(frames[index], "xyz").Z) <= 1;
            while (i + 1 < frames.Length && !Settled(i)) i++;
            if (!Settled(i)) yield break;
            var observedTakeoff = Point(frames[firstAir - 1], "xyz");
            var landing = Point(frames[i], "xyz");
            // Keep the original candidate selection as evidence. The corrected
            // pre-command launch point is validated below, not used to silently
            // erase a previously imported observation.
            if (landing.Z - observedTakeoff.Z is < 14 or > 96 || !SearchReturn.Near(observedTakeoff, landing, 230, 96))
                continue;
            int groundIndex = firstAir - 1;
            // A sparse author frame carrying Jump can already contain the
            // predicted origin while its reported velocity still says vz=0.
            // Use the preceding stable observation, before that input.
            if (groundIndex > 0 && (Buttons(frames[groundIndex]) & 16) != 0 &&
                MathF.Abs(Point(frames[groundIndex - 1], "velocity").Z) <= 1)
                groundIndex--;
            var takeoff = Point(frames[groundIndex], "xyz");
            var segment = frames[groundIndex..(i + 1)];
            var flight = segment.Select(row => Point(row, "xyz")).ToArray();
            var launchVelocity = XY(Point(frames[groundIndex], "velocity"));
            float uncertainty = (Tick(frames[firstAir]) - Tick(frames[groundIndex])) / 64f;
            bool stableLaunch = groundIndex > 0 && MathF.Abs(Point(frames[groundIndex - 1], "velocity").Z) <= 1 &&
                MathF.Abs(Point(frames[groundIndex - 1], "xyz").Z - takeoff.Z) <= 1;
            // Bound the immediate source transition, not the earlier stable
            // launch sample: intermediate run-up samples may legitimately
            // accelerate. 450 is the conservative full usercmd wish-speed
            // bound (before weapon caps); with the standard 12 acceleration,
            // even this generous model cannot explain the supplied 250→497
            // one-tick launch. Integer velocities add sqrt(2) rounding per end.
            float transition = (Tick(frames[firstAir]) - Tick(frames[firstAir - 1])) / 64f;
            float speedGain = XY(Point(frames[firstAir], "velocity")).Length() -
                XY(Point(frames[firstAir - 1], "velocity")).Length();
            string? rejection = speedGain > 450 * 12 * transition + 2 * MathF.Sqrt(2) ? "unsupported_launch_acceleration" :
                !stableLaunch ? "unproven_ground_launch" :
                AuthorDuck(frames[groundIndex]) ? "unsupported_grounded_crouch" :
                !FitsStandardHop(segment, Tick(frames[groundIndex]), takeoff.Z, AuthorDuck(frames[groundIndex]),
                    uncertainty, true, Tick(frames[firstAir])) ? "unsupported_vertical_motion" : null;
            var jump = new PlatformJump(takeoff, landing, launchVelocity,
                PresetId: $"{Id(trial)}:{Tick(frames[firstAir])}", Flight: flight, Priority: 3);
            jump = jump with { Motion = Motion("authored-position-estimate", segment, Tick(frames[groundIndex]),
                rejection, uncertainty, true), EstimateMotion = rejection is null,
                Observations = frames.Select(Observe).ToArray() };
            var runway = frames.Take(groundIndex + 1).Reverse()
                .TakeWhile(row => MathF.Abs(Point(row, "velocity").Z) <= 1).Select(row => Point(row, "xyz"));
            yield return WithRunup(jump, runway);
        }
    }

    private static PlatformJump ReadNav(JsonElement row)
    {
        var takeoff = Point(row, "takeoffCandidate");
        var landing = Point(row, "landingCandidate");
        var delta = XY(landing - takeoff);
        int priority = row.TryGetProperty("approxStaticCheck", out var check) &&
            check.GetProperty("sampleArcHit").ValueKind == JsonValueKind.False ? 4 : 5;
        var entry = row.GetProperty("runupCandidate");
        var velocity = Vector2.Normalize(delta) * Math.Clamp(delta.Length() / .5f, 50, 250);
        return WithRunup(new PlatformJump(takeoff, landing, velocity,
            entry.ValueKind == JsonValueKind.Array ? Point(entry) : null, Id(row), Priority: priority, EstimateMotion: true), []);
    }

    private const float SourceGravity = 800, SourceImpulse = 301.993f;

    private static JumpMotionContract Motion(string source, JsonElement[] samples, int firstTick,
        string? rejection, float clockUncertainty, bool author = false) => new(source, rejection is null, rejection,
        (Tick(samples[^1]) - firstTick) / 64f, SourceGravity, SourceImpulse,
        samples.Select(frame => new JumpFlightFrame((Tick(frame) - firstTick) / 64f, Point(frame, "xyz"),
            author ? AuthorDuck(frame) : Duck(frame))).ToArray(), clockUncertainty);

    private static bool FitsStandardHop(JsonElement[] samples, int firstTick, float originZ,
        bool initialDuck, float uncertainty, bool author, int firstAirTick = int.MinValue)
    {
        if (samples.Length < 3 || uncertainty <= 0 || !float.IsFinite(uncertainty)) return false;
        // Ground contact clamps the final Z; validate the airborne observations,
        // not a fictitious continuation through the landing surface. The error
        // bound accounts for source position quantization, one launch-time
        // interval, and first-order gravity integration over that interval.
        float quantization = author ? 1 : 1f / 32;
        for (int i = 1; i < samples.Length - 1; i++)
        {
            var frame = samples[i];
            if (Tick(frame) < firstAirTick) continue;
            float t = (Tick(frame) - firstTick) / 64f;
            if (t <= 0 || Tick(frame) <= Tick(samples[i - 1])) return false;
            bool duck = author ? AuthorDuck(frame) : Duck(frame);
            float z = Point(frame, "xyz").Z - originZ - 9 * ((duck ? 1 : 0) - (initialDuck ? 1 : 0));
            float expected = SourceImpulse * t - SourceGravity * t * t / 2;
            float error = 2 * quantization + SourceImpulse * uncertainty + SourceGravity * uncertainty * t / 2;
            // Sparse key observations do not prove that the pawn's crouch
            // origin had already changed on the same sample.
            if (author) error += 9;
            if (MathF.Abs(z - expected) > error) return false;
            if (author && frame.TryGetProperty("velocity", out var v))
            {
                float vz = Point(v).Z;
                if (MathF.Abs(vz - (SourceImpulse - SourceGravity * t)) > SourceGravity * uncertainty + 2)
                    return false;
            }
        }
        return Tick(samples[^1]) > Tick(samples[^2]);
    }

    private static JumpObservation Observe(JsonElement frame) => new(Tick(frame), Point(frame, "xyz"),
        frame.TryGetProperty("velocity", out var velocity) ? Point(velocity) : null, Ground(frame),
        frame.TryGetProperty("duck", out var duck) ? duck.GetBoolean() : null, Buttons(frame),
        frame.TryGetProperty("yaw", out var yaw) ? yaw.GetSingle() : null);
    private static bool Consecutive(JsonElement[] samples) =>
        samples.Zip(samples.Skip(1)).All(pair => Tick(pair.Second) == Tick(pair.First) + 1);
    private static bool? Ground(JsonElement frame) => frame.TryGetProperty("ground", out var ground) ? ground.GetBoolean() : null;
    private static bool Duck(JsonElement frame) => frame.TryGetProperty("duck", out var duck) && duck.GetBoolean();
    private static bool AuthorDuck(JsonElement frame) => (Buttons(frame) & 32) != 0;
    private static ulong Buttons(JsonElement frame) => frame.TryGetProperty("buttons", out var buttons) ? buttons.GetUInt64() : 0;

    private static PlatformJump WithRunup(PlatformJump jump, IEnumerable<Vector3> samples)
    {
        if (!jump.NeedsRunup || jump.Entry.HasValue) return jump;
        foreach (var point in samples)
            if (jump.AtRunupEntry(point)) return jump with { Entry = point };
        return jump with { Entry = jump.Takeoff - new Vector3(jump.LaunchDirection * 56, 0) };
    }

    private static JsonElement[] Rows(JsonElement value, string property) =>
        value.TryGetProperty(property, out var rows) ? rows.EnumerateArray().ToArray() : [];

    private static string Id(JsonElement row) => row.GetProperty("id").GetString()!;
    private static int Tick(JsonElement row) => row.GetProperty("tick").GetInt32();
    private static Vector3 Point(JsonElement row, string field) => Point(row.GetProperty(field));
    private static Vector3 Point(JsonElement xyz) => new(xyz[0].GetSingle(), xyz[1].GetSingle(), xyz[2].GetSingle());
    private static Vector2 XY(Vector3 v) => new(v.X, v.Y);
}
