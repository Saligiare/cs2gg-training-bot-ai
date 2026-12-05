using System.Numerics;

namespace CS2GGTrainingAim;

// Estimates may choose another supported point on the same landing surface.
// Recorded controls remain at their authored coordinates and never enter here.
internal static class PlatformJumpLanding
{
    private static readonly float[] Offsets = [0, MathF.PI / 4, -MathF.PI / 4,
        MathF.PI / 2, -MathF.PI / 2, 3 * MathF.PI / 4, -3 * MathF.PI / 4, MathF.PI];

    public static PlatformJump? ResolveEstimate(PlatformJump jump, float impulse, float gravity, float maximumSpeed,
        Func<Vector3, float, Vector3?> supported, Func<Vector3, Vector3, bool> connected,
        Func<PlatformJump, bool> canUse)
    {
        if (!jump.EstimateMotion || jump.Controls is not null || impulse <= 0 || gravity <= 0 ||
            supported(jump.Landing, 12) is not { } original) return null;
        foreach (var point in Candidates(original, jump.Takeoff))
        {
            // Equal height alone could select another crate across a gap. The
            // whole grounded hull must connect the candidate to this surface.
            if (supported(point, 8) is not { } landing || MathF.Abs(landing.Z - original.Z) > 8 ||
                !connected(original, landing)) continue;
            foreach (float back in new[] { 0f, 16f, 32f, 48f, 64f })
            {
                var delta = new Vector2(landing.X - jump.Takeoff.X, landing.Y - jump.Takeoff.Y);
                var direction = delta.LengthSquared() > 1 ? Vector2.Normalize(delta) : Vector2.Zero;
                var launch = jump.Takeoff - new Vector3(direction * back, 0);
                if (supported(launch, 12) is not { } takeoff || MathF.Abs(takeoff.Z - jump.Takeoff.Z) > 12) continue;
                var ballistic = (jump with { Takeoff = takeoff, Landing = landing, Entry = null })
                    .WithBallisticMotion(impulse, gravity, maximumSpeed);
                if (ballistic is null) continue;
                // Prefer the usual runway, then try the distance this hop
                // actually requires on a narrow intermediate platform.
                foreach (float distance in ballistic.NeedsRunup
                    ? new[] { 48f, 32f, ballistic.MinimumRunupDistance + 1 } : new[] { 0f })
                {
                    var entryPoint = takeoff - new Vector3(ballistic.LaunchDirection * distance, 0);
                    if (supported(entryPoint, 12) is not { } entry || !connected(jump.Entry ?? jump.Takeoff, entry)) continue;
                    if (ballistic.NeedsRunup && (!ballistic.AtRunupEntry(entry) || !connected(entry, takeoff))) continue;
                    var candidate = ballistic with { Entry = entry };
                    if (canUse(candidate)) return candidate;
                    break;
                }
            }
        }
        return null;
    }

    private static IEnumerable<Vector3> Candidates(Vector3 landing, Vector3 takeoff)
    {
        yield return landing;
        float heading = MathF.Atan2(landing.Y - takeoff.Y, landing.X - takeoff.X);
        // One player hull is 32 HU wide. Adjacent rings can clear an occupied
        // endpoint without moving the estimate off the supported platform.
        foreach (float radius in new[] { 16f, 32f, 48f, 64f })
            foreach (float offset in Offsets)
                yield return landing + new Vector3(MathF.Cos(heading + offset) * radius,
                    MathF.Sin(heading + offset) * radius, 0);
    }
}
