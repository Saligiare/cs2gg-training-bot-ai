using System.Numerics;
using System.Runtime.InteropServices;
using BotControllerApi;
using CounterStrikeSharp.API;

namespace CS2GGTrainingAim;

// A short, cancellable handoff to BotController for a verified local segment.
// Native navigation still handles the route to the segment and resumes after it.
internal sealed class PlatformJumpInput(IJumpPulseChannel? jumpPulse = null, Func<float>? maximumGroundSpeed = null)
{
    private const float RecoveryGrace = .5f;
    private const float RetryDelay = .75f;
    private const float GroundConnectorDeadline = 1.5f;
    internal const float GroundConnectorMaxDistance = 128;
    internal const float GroundConnectorArrivalDistance = 36;
    internal const float GroundWaypointArrivalDistance = 4;
    // The movement token already replaces Forward, Back, Moveleft and Moveright.
    // Suppressing those keys also zeroes the token's analog axes in BotController.
    private const PlayerButtons OwnedMovement = PlayerButtons.Jump | PlayerButtons.Duck |
        PlayerButtons.Left | PlayerButtons.Right | PlayerButtons.Run | PlayerButtons.Speed | PlayerButtons.Walk;
    private readonly HashSet<PlatformJump> _attempted = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PlatformJump> _routeUnavailable = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<PlatformJump> _unavailable = new(ReferenceEqualityComparer.Instance);
    private readonly List<(PlatformJump Route, bool NeedsReposition)> _runupFailures = [];
    private readonly List<(PlatformJump Route, float Until)> _retryAfter = [];
    private PlatformJump? _jump;
    private long _movement, _press, _duck, _suppression, _modifiers;
    private IJumpPulseChannel? _activePulse;
    private PlayerButtons _suppressedButtons;
    private ulong _modifierMask;
    private bool _ownsAiLock;
    private Vector2 _movementAxes;
    private float _movementYaw;
    private float _started, _pressedAt;
    private Vector3? _entryAlignment;
    private Vector3? _groundConnectorTarget;
    private float _groundConnectorArrivalDistance;
    private float _now;
    private bool _airborne;
    private int _flightPoint;
    private int _launchRechecks;
    public bool Active => _jump is not null;
    public bool WalkingConnector => _groundConnectorTarget.HasValue;
    public bool LaunchCommitted => _press > 0;
    public JumpPulseStatus ReadPulseStatus(int slot) => _press > 0 ? _activePulse!.Status(slot,_press) : JumpPulseStatus.Missing;
    public bool NativePulseWritten { get; private set; }
    public bool AllowsAirCombat { get; private set; }
    public PlatformJump? Current => _jump;
    public float PeakZ { get; private set; }
    public Vector3? LaunchPosition { get; private set; }
    public JumpControlFailure? ControlFailure { get; private set; }
    public (PlatformJump Jump, string Stage)? LastRunupFailure { get; private set; }
    public void SetTime(float now) => _now = now;
    public void ClearControlFailure() => ControlFailure = null;

    public bool WasAttempted(PlatformJump jump) =>
        MatchesAttempt(_attempted, jump) || MatchesAttempt(_unavailable, jump) || MatchesAttempt(_routeUnavailable, jump);

    public bool MayTry(PlatformJump jump)
    {
        foreach (var retry in _retryAfter)
            if (retry.Until > _now && SameRoute(retry.Route, jump)) return false;
        return !WasAttempted(jump);
    }

    private static bool MatchesAttempt(HashSet<PlatformJump> attempts, PlatformJump jump)
    {
        foreach (var previous in attempts)
            if (SameRoute(previous, jump)) return true;
        return false;
    }

    // Local hops can get new IDs when the target shifts slightly. Apply the
    // same equivalence before a retry as when retiring a failed route.
    private static bool SameRoute(PlatformJump previous, PlatformJump jump) =>
        ReferenceEquals(previous, jump) || previous.PresetId is not null && previous.PresetId == jump.PresetId ||
        SearchReturn.Near(previous.Takeoff, jump.Takeoff, 88, 12) &&
        SearchReturn.Near(previous.Landing, jump.Landing, 32, 12) &&
        Vector2.Dot(previous.LaunchDirection, jump.LaunchDirection) >= .85f;

    public bool ShouldApproach(PlatformJump? jump, Vector3 position) =>
        jump is not null && jump.Executable && MayTry(jump) && jump.CanApproach(position);

    public void SkipApproach(PlatformJump jump,bool routeFailure=false)
    { if(routeFailure)_routeUnavailable.Add(jump);else _unavailable.Add(jump); }
    public void ReconsiderRouteFailures()=>_routeUnavailable.Clear();
    public bool NeedsReposition(PlatformJump jump)
    {
        foreach (var failure in _runupFailures)
            if (failure.NeedsReposition && SameRoute(failure.Route, jump)) return true;
        return false;
    }

    public void Repositioned(PlatformJump jump)
    {
        int failure = _runupFailures.FindIndex(attempt => SameRoute(attempt.Route, jump));
        if (failure >= 0) _runupFailures[failure] = (_runupFailures[failure].Route, false);
    }

    public long StartApproachSuppression(IBotControllerApi api, int slot, PlatformJump jump) =>
        Suppress(api, slot, jump, PlayerButtons.Jump, "approach_suppression");

    public long StartGroundApproachSuppression(IBotControllerApi api, int slot) =>
        Suppress(api, slot, null, PlayerButtons.Jump, "ground_suppression");

    private long Suppress(IBotControllerApi api, int slot, PlatformJump? jump, PlayerButtons buttons, string stage)
    {
        string? reason = null;
        var channel = jumpPulse ?? api as IJumpPulseChannel;
        var token = channel is null ? api.StartUsercmdSuppression(slot, (ulong)buttons) :
            channel.StartSuppression(api, slot, (ulong)buttons, out reason);
        if (token <= 0 && jump is not null) ControlFailure = new(jump, stage, reason);
        return token;
    }

    public bool TryStartGroundConnector(IBotControllerApi api, int slot, Vector3 target, float now,
        float arrivalDistance = GroundConnectorArrivalDistance)
    {
        if (Active || WalkingConnector || api.IsLocked(slot, LockKind.All) || !api.Lock(slot, LockKind.All))
            return false;
        _ownsAiLock = true;
        _suppression = Suppress(api, slot, null, OwnedMovement, "ground_connector");
        if (_suppression > 0) _movement = api.StartUsercmdMovement(slot, 0, 0);
        if (_movement <= 0)
        {
            Release(api, slot);
            return false;
        }
        _started = now;
        _groundConnectorTarget = target;
        _groundConnectorArrivalDistance = arrivalDistance;
        return true;
    }

    public GroundConnectorOutcome UpdateGroundConnector(IBotControllerApi api, int slot, Vector3 position,
        Vector2 velocity, float yaw, bool grounded, float now)
    {
        if (_groundConnectorTarget is not { } target) return GroundConnectorOutcome.None;
        if (!grounded || now - _started > GroundConnectorDeadline ||
            !SearchReturn.Near(position, target, GroundConnectorMaxDistance, ParkourNavigation.NativeStepHeight))
        {
            Release(api, slot);
            return GroundConnectorOutcome.Failed;
        }
        if (SearchReturn.Near(position, target, _groundConnectorArrivalDistance, 8))
        {
            Release(api, slot);
            return GroundConnectorOutcome.Arrived;
        }

        float speedLimit = maximumGroundSpeed?.Invoke() ?? 250;
        if (float.IsFinite(speedLimit) && speedLimit > 0)
        {
            var offset = new Vector2(target.X - position.X, target.Y - position.Y);
            float distance = offset.Length();
            float slowAt = MathF.Max(0, _groundConnectorArrivalDistance - 12);
            float desiredSpeed = MathF.Min(MathF.Min(140, speedLimit), MathF.Max(4, distance - slowAt) * 8);
            var desired = offset * (desiredSpeed / MathF.Max(distance, .001f));
            if (WriteMovement(api, slot, GroundSteering(desired, velocity, yaw, speedLimit), yaw))
                return GroundConnectorOutcome.Following;
        }
        Release(api, slot);
        return GroundConnectorOutcome.Failed;
    }

    public JumpOutcome TryStart(IBotControllerApi api, int slot, PlatformJump jump, Vector3 position, float yaw,
        bool grounded, float now, bool verifiedRunup = false, Vector3? entryAlignment = null)
    {
        SetTime(now);
        ClearControlFailure();
        if (entryAlignment is { } entry && (!verifiedRunup || !grounded || !jump.AtRunupEntry(entry) ||
            !SearchReturn.Near(position, entry, 32, 12))) return JumpOutcome.None;
        bool runway = verifiedRunup && grounded && (entryAlignment.HasValue ||
            (jump.NeedsRunup ? jump.AtRunupEntry(position) : jump.WithinRunup(position)));
        bool atTakeoff = jump.CanStart(position, grounded) &&
            (!jump.NeedsRunup || SearchReturn.Near(position, jump.Takeoff, 10, 10));
        if (Active || WalkingConnector || jump.EstimateMotion || !ShouldApproach(jump, position) ||
            !(atTakeoff || runway))
            return JumpOutcome.None;
        var pulse = jumpPulse ?? api as IJumpPulseChannel;
        if (pulse is null) return RejectStart(api, slot, jump, "pulse_unavailable");
        // The upstream All lock suspends bot Update/Upkeep, not physics.
        // Keep another owner's lock intact instead of sharing or stealing it.
        if (api.IsLocked(slot, LockKind.All)) return JumpOutcome.None;
        if (!api.Lock(slot, LockKind.All)) return RejectStart(api, slot, jump, "ai_lock");
        _ownsAiLock = true;
        _activePulse = pulse;
        // Own movement/stance keys before adding inputs. In particular, an AI
        // walk/speed modifier must not keep a run-up below its launch speed.
        _suppression = Suppress(api, slot, jump, OwnedMovement, "launch_suppression");
        if (_suppression <= 0) return RejectStart(api, slot, jump, "launch_suppression", ControlFailure?.Reason);
        _suppressedButtons = OwnedMovement;
        var move = jump.AttackOnly || entryAlignment.HasValue ? Vector2.Zero : jump.Steering(position, yaw, launched: false);
        _movement = api.StartUsercmdMovement(slot, move.X, move.Y);
        if (_movement <= 0) return RejectStart(api, slot, jump, "movement_start");
        PeakZ = position.Z;
        LaunchPosition = null;
        _started = now;
        _entryAlignment = entryAlignment;
        _flightPoint = 0;
        _launchRechecks = 0;
        _jump = jump;
        return JumpOutcome.Started;
    }

    private JumpOutcome RejectStart(IBotControllerApi api, int slot, PlatformJump jump, string stage, string? reason = null)
    {
        ControlFailure = new(jump, stage, reason);
        if (!jump.AttackOnly) DelayRetry(jump);
        Release(api, slot);
        return JumpOutcome.Rejected;
    }

    private void DelayRetry(PlatformJump jump)
    {
        _retryAfter.RemoveAll(retry => retry.Until <= _now);
        _retryAfter.Add((jump, _now + RetryDelay));
    }

    public JumpOutcome Update(IBotControllerApi api, int slot, PlatformJump? target,
        Vector3 position, Vector2 velocity, float yaw, bool grounded, float now,
        Func<PlatformJump,Vector3,Vector2,JumpLaunchStatus>? validateLaunch = null,
        Func<PlatformJump,Vector3,bool>? verifyLanding = null)
    {
        SetTime(now);
        ClearControlFailure();
        if (_jump is not { } jump) return JumpOutcome.None;
        PeakZ = MathF.Max(PeakZ, position.Z);
        if (_press <= 0 && !ReferenceEquals(jump, target))
        {
            Cancel(api, slot);
            return JumpOutcome.None;
        }
        if (_entryAlignment is { } entry)
        {
            if (!grounded || now - _started > .65f)
                return FailRunup(api, slot, jump, grounded ? "alignment_timeout" : "alignment_left_ground");
            bool atEntry = SearchReturn.Near(position, entry, 4, 8) && jump.AtRunupEntry(position);
            if (atEntry && velocity.LengthSquared() <= 30 * 30)
            {
                _entryAlignment = null;
                _started = now;
            }
            else
            {
                float speedLimit = maximumGroundSpeed?.Invoke() ?? 250;
                if (!float.IsFinite(speedLimit) || speedLimit <= 0)
                    return FailRunup(api, slot, jump, "alignment_speed_unavailable");
                // Finish the last few native-path units within this same
                // lease, braking from measured momentum before the run-up.
                var offset = new Vector2(entry.X - position.X, entry.Y - position.Y);
                var direction = offset / MathF.Max(offset.Length(), .001f);
                var desired = atEntry ? Vector2.Zero : direction * MathF.Min(80, speedLimit);
                return WriteMovement(api, slot, GroundSteering(desired, velocity, yaw, speedLimit), yaw)
                    ? JumpOutcome.None : End(api, slot, JumpOutcome.Rejected);
            }
        }
        if (_airborne && grounded)
        {
            bool landed = LaunchPosition is { } launchPoint && PeakZ > launchPoint.Z + 1 &&
                (jump.ReachedLanding(position) || !jump.AttackOnly && SearchReturn.Near(position,jump.Landing,72,8) &&
                    (jump.Landing.Z <= jump.Takeoff.Z || position.Z > launchPoint.Z + ParkourNavigation.NativeStepHeight) &&
                    verifyLanding?.Invoke(jump,position) == true);
            return End(api, slot, landed ? JumpOutcome.Landed : JumpOutcome.Missed);
        }
        if (_press > 0)
        {
            // A missed deck can leave the bot airborne until the lower floor.
            // Keep the input lease through that recovery so native combat does
            // not take over mid-fall. Retain a bound for a missing landing.
            if (!NativePulseWritten)
            {
                switch (_activePulse!.Status(slot, _press))
                {
                    case JumpPulseStatus.Written:
                        NativePulseWritten = true;
                        break;
                    case JumpPulseStatus.Queued when grounded && now - _pressedAt <= .18f:
                        return JumpOutcome.None;
                    default:
                        ControlFailure = new(jump, "pulse_unwritten");
                        return End(api, slot, JumpOutcome.Missed);
                }
            }
            if (now - _pressedAt > jump.FlightDeadline + (_airborne ? RecoveryGrace : 0))
                return End(api, slot, JumpOutcome.Missed);
            // Consume the current observation before applying the grounded
            // launch deadline. A delayed tick can first observe a bot already
            // in flight; that is evidence of a successful launch, not a miss.
            if (!grounded && !_airborne)
            {
                _airborne = true;
                // Keep crouch for the whole allowed traversal, then release
                // explicitly on landing/cancel. A shorter timed press could
                // stand the bot up before an otherwise valid landing.
                if (!jump.AttackOnly && jump.Controls is null && !SetFlightButtons(api, slot, jump, true, 0))
                    return End(api, slot, JumpOutcome.Rejected);
            }
            if (!_airborne && now - _pressedAt > .18f) return End(api, slot, JumpOutcome.Missed);
        }

        // A blocked launch is not permission to keep accelerating over the
        // ledge. Inspect before writing this frame's movement command.
        bool ready = _press <= 0 && grounded && jump.ReadyToJump(position, velocity);
        bool projectedCheck = !ready && _press <= 0 && grounded && validateLaunch is not null &&
            jump.CanCheckProjectedLaunch(position, velocity);
        ready |= projectedCheck;
        if (_press <= 0 && jump.NeedsRunup && jump.RunupProgress(position) > 6)
            return FailRunup(api, slot, jump, "runup_overshot");
        if (ready)
        {
            var launch = validateLaunch?.Invoke(jump, position, velocity) ??
                (jump.AttackOnly ? JumpLaunchStatus.Unsupported : JumpLaunchStatus.Ready);
            bool estimated = jump.Motion?.Source == "estimated-single-hop";
            if (estimated && launch == JumpLaunchStatus.Obstructed && _launchRechecks < 2)
            {
                // Stop adding acceleration at a blocked takeoff. A moving
                // pawn can enter a clear pose on the next command, so keep
                // ownership briefly and recheck actual geometry before Jump.
                _launchRechecks++;
                return WriteMovement(api, slot, Vector2.Zero, yaw)
                    ? JumpOutcome.None : End(api, slot, JumpOutcome.Rejected);
            }
            if (launch == JumpLaunchStatus.Unsupported && (estimated || projectedCheck)) ready = false;
            else if (launch == JumpLaunchStatus.Unsupported && jump.Controls is { Count: > 0 } &&
                jump.NeedsRunup && jump.RunupProgress(position) < 0 && _launchRechecks < 3)
            {
                // The first in-window command can still be several units
                // behind the recorded pose. Continue only toward takeoff,
                // rechecking the actual trajectory before any jump pulse.
                _launchRechecks++;
                ready = false;
            }
            else if (launch != JumpLaunchStatus.Ready)
                return launch == JumpLaunchStatus.Obstructed ? End(api, slot, JumpOutcome.LaunchBlocked) :
                    FailRunup(api, slot, jump, "launch_unsupported");
        }

        Vector3? flightTarget = null;
        if (_press > 0 && jump.Flight is { Count: > 1 } flight)
        {
            float closest = float.PositiveInfinity;
            for (int i = _flightPoint; i < flight.Count - 1; i++)
            {
                float distance = Vector3.DistanceSquared(position, flight[i]);
                if (distance >= closest) continue;
                closest = distance;
                _flightPoint = i;
            }
            flightTarget = flight[Math.Min(_flightPoint + 2, flight.Count - 1)];
        }
        var control = _press > 0 ? jump.ControlAt(now - _pressedAt) : null;
        bool ballistic = jump.Motion?.Source == "estimated-single-hop";
        var move = control?.RelativeTo(yaw) ?? (jump.AttackOnly || _press > 0 && ballistic ? Vector2.Zero :
            jump.Steering(position, yaw, _press > 0, flightTarget));
        if (control is not null && !SetFlightButtons(api, slot, jump, control.Duck, control.Modifiers))
            return End(api, slot, JumpOutcome.Rejected);
        if (_press <= 0 && jump.NeedsRunup)
        {
            float speedLimit = maximumGroundSpeed?.Invoke() ?? 250;
            if (!float.IsFinite(speedLimit) || speedLimit <= 0)
                return FailRunup(api, slot, jump, "runup_speed_unavailable");
            // Use normalized usercmd axes and correct both components of
            // the measured velocity, including lateral drift from MoveTo.
            var wanted = jump.RunupVelocity(position, yaw);
            move = wanted / speedLimit + (wanted - PlatformJump.CommandAxes(velocity, yaw)) * .01f;
            move /= MathF.Max(1, move.Length());
        }
        if (!WriteMovement(api, slot, move, yaw))
            return End(api, slot, JumpOutcome.Rejected);

        if (_press <= 0)
        {
            if (!grounded) return FailRunup(api, slot, jump, "runup_left_ground");
            if (ready)
            {
                if (jump.ControlAt(0) is { } first)
                {
                    var recorded = first.RelativeTo(yaw);
                    if (!WriteMovement(api, slot, recorded, yaw) ||
                        !SetFlightButtons(api, slot, jump, first.Duck, first.Modifiers))
                        return End(api, slot, JumpOutcome.Rejected);
                }
                else if (ballistic && !WriteMovement(api, slot, Vector2.Zero, yaw))
                    return End(api, slot, JumpOutcome.Rejected);
                _press = _activePulse!.Queue(slot);
                if (_press <= 0)
                {
                    ControlFailure = new(jump, "pulse_queue");
                    return End(api, slot, JumpOutcome.Rejected);
                }
                if (!jump.AttackOnly) _attempted.Add(jump);
                LaunchPosition = position;
                PeakZ = position.Z;
                _pressedAt = now;
                return JumpOutcome.Pressed;
            }
            if (now - _started > .85f) return FailRunup(api, slot, jump, "runup_timeout");
        }
        return JumpOutcome.None;
    }

    public bool TryEnableAirCombat(IBotControllerApi api, int slot)
    {
        if (AllowsAirCombat) return true;
        if (!_airborne || !NativePulseWritten || !_ownsAiLock || _activePulse is null) return false;
        // Native aim can turn the pawn before this movement command is used.
        // Publish yaw-stable axes before letting its combat AI run again.
        if (!_activePulse.UpdateMovementForYaw(slot, _movement, _movementAxes, _movementYaw) ||
            !api.Unlock(slot, LockKind.All)) return false;
        _ownsAiLock = false;
        AllowsAirCombat = true;
        return true;
    }

    private bool WriteMovement(IBotControllerApi api, int slot, Vector2 axes, float yaw)
    {
        bool written = AllowsAirCombat ? _activePulse!.UpdateMovementForYaw(slot, _movement, axes, yaw) :
            api.UpdateUsercmdMovement(slot, _movement, axes.X, axes.Y);
        if (written) { _movementAxes = axes; _movementYaw = yaw; }
        return written;
    }

    private static Vector2 GroundSteering(Vector2 desiredVelocity, Vector2 velocity, float yaw, float speedLimit)
    {
        var wanted = PlatformJump.CommandAxes(desiredVelocity, yaw);
        var move = wanted / speedLimit + (wanted - PlatformJump.CommandAxes(velocity, yaw)) * .01f;
        return move / MathF.Max(1, move.Length());
    }

    private bool SetFlightButtons(IBotControllerApi api, int slot, PlatformJump jump, bool duck, ulong modifiers)
    {
        // Native suppression takes precedence over timed injections. A held
        // flight button belongs to the injection until the next stance change.
        var held = (PlayerButtons)modifiers | (duck ? PlayerButtons.Duck : 0);
        var mask = OwnedMovement & ~held;
        if (_suppressedButtons != mask)
        {
            long next = Suppress(api, slot, jump, mask, "flight_suppression");
            if (next <= 0) return false;
            if (!api.CancelUsercmdSuppression(slot, _suppression))
            {
                api.CancelUsercmdSuppression(slot, next);
                return false;
            }
            _suppression = next;
            _suppressedButtons = mask;
        }
        return SetDuck(api, slot, duck) && SetModifiers(api, slot, modifiers);
    }

    private bool SetModifiers(IBotControllerApi api, int slot, ulong mask)
    {
        if (mask == _modifierMask) return true;
        if (_modifiers > 0 && !api.CancelUsercmdInjection(slot, _modifiers)) return false;
        _modifiers = 0;
        _modifierMask = mask;
        if (mask == 0) return true;
        _modifiers = api.InjectUsercmd(slot, mask, InputDurationMilliseconds);
        return _modifiers > 0;
    }

    private bool SetDuck(IBotControllerApi api, int slot, bool held)
    {
        if (held && _duck <= 0)
        {
            _duck = api.InjectUsercmd(slot, (ulong)PlayerButtons.Duck, InputDurationMilliseconds);
            return _duck > 0;
        }
        if (!held && _duck > 0)
        {
            if (!api.CancelUsercmdInjection(slot, _duck)) return false;
            _duck = 0;
        }
        return true;
    }

    private int InputDurationMilliseconds => (int)MathF.Ceiling(((_jump?.FlightDeadline ?? 1) + RecoveryGrace) * 1000);

    private JumpOutcome FailRunup(IBotControllerApi api, int slot, PlatformJump jump, string stage)
    {
        LastRunupFailure = (jump, stage);
        return End(api, slot, JumpOutcome.RunupUnavailable);
    }

    private JumpOutcome End(IBotControllerApi api, int slot, JumpOutcome outcome)
    {
        if (outcome == JumpOutcome.Rejected && _jump is { } rejected)
            ControlFailure ??= new(rejected, "traversal_input");
        if (_jump is { AttackOnly: false } jump)
        {
            if (outcome == JumpOutcome.Landed)
            {
                _attempted.Remove(jump);
                _runupFailures.RemoveAll(attempt => SameRoute(attempt.Route, jump));
            }
            if (outcome == JumpOutcome.RunupUnavailable)
            {
                int failure = _runupFailures.FindIndex(attempt => SameRoute(attempt.Route, jump));
                if (failure < 0) _runupFailures.Add((jump, true));
                else
                {
                    _unavailable.Add(_runupFailures[failure].Route);
                    _unavailable.Add(jump);
                    _runupFailures.RemoveAt(failure);
                }
            }
            if (outcome == JumpOutcome.Rejected && NativePulseWritten) _unavailable.Add(jump);
            if (!NativePulseWritten && ReferenceEquals(ControlFailure?.Route, jump))
            {
                // A failed token or a pulse that never reached a command is
                // not an attempted jump. Retain the geometry and retry later.
                _attempted.Remove(jump);
                DelayRetry(jump);
            }
            if (outcome == JumpOutcome.LaunchBlocked) DelayRetry(jump);
        }
        Release(api, slot);
        return outcome;
    }

    public void Cancel(IBotControllerApi api, int slot, bool releaseAiLock = true)
    {
        // A menu pause / session cancellation is not a failed landing.
        if (_jump is { } jump) _attempted.Remove(jump);
        Release(api, slot, releaseAiLock);
    }

    private void Release(IBotControllerApi api, int slot, bool releaseAiLock = true)
    {
        if (_movement > 0) api.CancelUsercmdMovement(slot, _movement);
        if (_press > 0) _activePulse!.Cancel(slot, _press);
        if (_duck > 0) api.CancelUsercmdInjection(slot, _duck);
        if (_modifiers > 0) api.CancelUsercmdInjection(slot, _modifiers);
        if (_suppression > 0) api.CancelUsercmdSuppression(slot, _suppression);
        if (_ownsAiLock && releaseAiLock) api.Unlock(slot, LockKind.All);
        _ownsAiLock = false;
        _movement = _press = _duck = _suppression = _modifiers = 0;
        _suppressedButtons = 0;
        _modifierMask = 0;
        _activePulse = null;
        NativePulseWritten = false;
        AllowsAirCombat = false;
        _jump = null;
        _entryAlignment = null;
        _groundConnectorTarget = null;
        _airborne = false;
    }
}

internal enum JumpPulseStatus { Missing, Queued, Written }

internal enum GroundConnectorOutcome { None, Following, Arrived, Failed }

internal sealed record JumpControlFailure(PlatformJump Route, string Stage, string? Reason = null);

internal interface IJumpPulseChannel
{
    long Queue(int slot);
    JumpPulseStatus Status(int slot, long token);
    void Cancel(int slot, long token);
    bool UpdateMovementForYaw(int slot, long token, Vector2 axes, float yaw) => false;
    long StartSuppression(IBotControllerApi api, int slot, ulong buttons, out string? reason)
    {
        reason = null;
        return api.StartUsercmdSuppression(slot, buttons);
    }
}

// Shares the loaded BotController with the movement and crouch leases.
internal sealed class NativeJumpPulseChannel(nint pawn) : IJumpPulseChannel
{
    public static void CheckExports()
    {
        // Invalid inputs exercise export resolution without scheduling a jump.
        _ = QueueJumpPulse(-1, 0, 0);
        _ = GetJumpPulseStatus(-1, 0);
        _ = CancelJumpPulse(-1, 0);
        _ = UpdateUsercmdMovementForYaw(-1, 0, 0, 0, 0);
        _ = StartUsercmdSuppressionWithStatus(-1, 0, out _);
    }

    public long Queue(int slot) => QueueJumpPulse(slot, pawn, 0);
    public JumpPulseStatus Status(int slot, long token) => (JumpPulseStatus)GetJumpPulseStatus(slot, token);
    public void Cancel(int slot, long token) => _ = CancelJumpPulse(slot, token);
    public bool UpdateMovementForYaw(int slot, long token, Vector2 axes, float yaw) =>
        UpdateUsercmdMovementForYaw(slot, token, axes.X, axes.Y, yaw) == 0;

    public long StartSuppression(IBotControllerApi api, int slot, ulong buttons, out string? reason)
    {
        long token = StartUsercmdSuppressionWithStatus(slot, buttons, out nint failure);
        reason = failure == 0 ? null : Marshal.PtrToStringUTF8(failure);
        return token;
    }

    [DllImport("BotController", EntryPoint = "BotController_QueueJumpPulse", CallingConvention = CallingConvention.Cdecl)]
    private static extern long QueueJumpPulse(int slot, nint pawn, float when);
    [DllImport("BotController", EntryPoint = "BotController_GetJumpPulseStatus", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetJumpPulseStatus(int slot, long token);
    [DllImport("BotController", EntryPoint = "BotController_CancelJumpPulse", CallingConvention = CallingConvention.Cdecl)]
    private static extern int CancelJumpPulse(int slot, long token);

    [DllImport("BotController", EntryPoint = "BotController_UpdateUsercmdMovementForYaw", CallingConvention = CallingConvention.Cdecl)]
    private static extern int UpdateUsercmdMovementForYaw(int slot, long token, float forward, float left, float sourceYaw);

    [DllImport("BotController", EntryPoint = "BotController_StartUsercmdSuppressionWithStatus", CallingConvention = CallingConvention.Cdecl)]
    private static extern long StartUsercmdSuppressionWithStatus(int slot, ulong buttons, out nint failure);
}

internal enum JumpLaunchStatus { Ready, Obstructed, Unsupported }
internal enum JumpOutcome { None, Started, Pressed, Landed, Missed, Rejected, RunupUnavailable, LaunchBlocked }
