using System.Numerics;
using BotControllerApi;

namespace CS2GGTrainingAim;

internal sealed record NavigationAction(Vector3? Goal = null, PlatformJump? Jump = null, bool VerifiedRunup = false,
    bool Attack = false, bool ApproachingJump = false);
internal readonly record struct BotMotion(Vector3 Position, Vector2 Velocity, float Yaw, bool Grounded);

// One route executor per pawn. Ground goals and input traversal are mutually
// exclusive phases; providers do not independently decide when to take over.
internal sealed class BotNavigationAgent(nint pawn, nint bot)
{
    public nint Pawn { get; } = pawn;
    public nint Bot { get; set; } = bot;
    public SearchReturn Search { get; } = new();
    public PlatformJumpInput Jump { get; } = new();
    private bool _combatAllowed;
    public bool Traversing => Jump.Active;
    public bool AllowsCombat => _combatAllowed && !Traversing;
    public int MovementOwner(bool paused) => paused || Traversing ? 2 : 1;

    public JumpOutcome Tick(IBotControllerApi api, int slot, BotMotion motion, float now,
        bool planDue, Func<NavigationAction> plan, Action<NavigationAction> executeGround,
        Func<PlatformJump, bool> stillRelevant)
    {
        Jump.SetTime(now);
        if (Jump.Active)
        {
            var active = Jump.Current;
            var outcome = Jump.Update(api, slot, active is not null && stillRelevant(active) ? active : null,
                motion.Position, motion.Velocity, motion.Yaw, motion.Grounded, now);
            // Rebind ground navigation at the handoff. Leaving its old takeoff
            // goal active after landing would immediately steer the bot back.
            if (!Jump.Active) Apply(plan(), executeGround);
            return outcome;
        }
        if (!planDue) return JumpOutcome.None;
        if (api.IsLocked(slot, LockKind.All)) return JumpOutcome.None;
        var action = plan();
        Apply(action, executeGround);
        if (action.Jump is not { } jump) return JumpOutcome.None;
        var started = Jump.TryStart(api, slot, jump, motion.Position, motion.Yaw,
            motion.Grounded, now, action.VerifiedRunup);
        if (started != JumpOutcome.Started) return started;
        var first = Jump.Update(api, slot, stillRelevant(jump) ? jump : null,
            motion.Position, motion.Velocity, motion.Yaw, motion.Grounded, now);
        return first == JumpOutcome.None ? JumpOutcome.Started : first;
    }

    private void Apply(NavigationAction action, Action<NavigationAction> executeGround)
    {
        if (action.Attack && (action.Goal.HasValue || action.Jump is not null))
            throw new InvalidOperationException("Combat and traversal cannot own the same action.");
        _combatAllowed = action.Attack;
        executeGround(action);
    }

    public void Cancel(IBotControllerApi api, int slot)
    {
        _combatAllowed = false;
        Jump.Cancel(api, slot);
    }
}
