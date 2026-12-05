using System.Numerics;
using BotControllerApi;
using CounterStrikeSharp.API;
using CS2GGTrainingAim;

namespace BotState;

internal readonly record struct SmarterMotion(Vector3 Position, Vector2 Velocity, float Yaw, bool Grounded);
internal readonly record struct SmarterEnemy(nint Handle, Vector3? VisibleGroundPosition, bool Visible, bool ConfirmedGone = false);

// An optional movement decision belonging to Smarter-Bot. It receives only
// Smarter's perceived enemy, never the Training player's omniscient location.
internal sealed class SmarterJumpState(IJumpPulseChannel? jumpPulse = null, Func<float>? maximumGroundSpeed = null)
{
    private const float SightGap = .35f;
    private const float SightMemory = 2f;
    private const float LandingContinuation = 3f;
    private const float LandingPlanningWindow = .125f;
    private const float MaximumUnseenContinuation = 8f;
    private const float ApproachInputRetryDelay = .5f;
    private const float GroundWaypointHeightTolerance = 16;
    public PlatformJumpInput Input { get; } = new(jumpPulse, maximumGroundSpeed);
    private nint _enemy;
    private Vector3? _lastSeen;
    private float _lastSeenAt = float.NegativeInfinity;
    private float _continueAfterLandingUntil = float.NegativeInfinity;
    private float _landingPlanUntil = float.NegativeInfinity;
    private bool _continueAcrossGap;
    private NavigationPlan? _plan;
    private Vector3? _plannedTarget;
    private int _waypoint;
    private Vector3? _runup;
    private float _nextPlan;
    private bool _ownsApproach;
    private bool _nativeAirborneApproach;
    private float _lastGroundedApproachHeight;
    private Vector3? _approachGoal;
    private long _approachJumpSuppression;
    private float _retryApproachInputAt;
    private float _nextAlignmentCheck;
    private (Vector3 Position, float RetryAt)? _failedGroundTarget;
    public Vector3? LastSeenTarget => _lastSeen;
    public JumpOutcome LastOutcome { get; private set; }
    public bool AttackHopFrame { get; private set; }
    public bool GroundConnectorFrame { get; private set; }
    public string? PlanReason => _plan?.Reason ?? (WaitingForGroundRetry ? "ground_retry" : null);
    public (int Index, int Count) ApproachProgress => (_waypoint, _plan?.GroundPath.Count ?? 0);
    public PlatformJump? PlannedJump => _plan?.Jump;
    public bool OwnsInput => Input.Active || Input.WalkingConnector;
    public bool Approaching => _ownsApproach;
    public bool Planning => _plan?.Status == NavigationStatus.Pending;
    public bool NoRoute => _plan?.Status == NavigationStatus.NoRoute;
    public bool WaitingForGroundRetry => _failedGroundTarget.HasValue;
    public bool NeedsFollowupHop => _continueAcrossGap;
    public bool FollowsGroundRouteTo(Vector3 target) => (_ownsApproach || Input.WalkingConnector) && _plan?.Status == NavigationStatus.Walk &&
        _plannedTarget is { } planned && SearchReturn.Near(planned, target, 48, ParkourNavigation.NativeStepHeight);
    public bool FollowsJumpRouteTo(Vector3 target) => (_ownsApproach || Input.Active) && _plan?.Status == NavigationStatus.Jump &&
        _plannedTarget is { } planned && SearchReturn.Near(planned, target, 48, ParkourNavigation.NativeStepHeight);
    public float ApproachTolerance => _plan?.Jump is not null &&
        (_runup.HasValue || _waypoint >= _plan.GroundPath.Count - 1) ||
        _plan is { DirectWalkTail: true } walk && _waypoint >= walk.GroundPath.Count - 2 ? 12 : 24;
    public float ApproachHeightTolerance => _plan?.Jump is not null && ApproachTolerance == 12 ?
        12 : GroundWaypointHeightTolerance;
    public bool RecentlySaw(nint enemy, float now) => _enemy != 0 &&
        (enemy == 0 || _enemy == enemy) && now - _lastSeenAt <= SightMemory;

    public bool Tick(IBotControllerApi api, int slot, SmarterMotion motion, SmarterEnemy enemy, bool enabled, float now,
        Func<Vector3, PlatformJumpInput, NavigationPlan> plan,
        Func<PlatformJump, bool> hasRunup, Func<PlatformJump, Vector3?> findRunup,
        Func<Vector3,bool> moveTo, Action finishApproach,
        Func<Vector3,NativeTaskFeedback>? observeRoute = null,
        Func<PlatformJump,Vector3,Vector2,JumpLaunchStatus>? validateLaunch = null,
        Func<PlatformJump,Vector3,bool>? verifyLanding = null,
        Func<Vector3,Vector3,bool>? canWalkAfterLanding = null,
        Func<Vector3,Vector3,bool>? canAlignRunup = null,
        bool approachDisconnected = false,
        Func<Vector3,bool>? nativeLadderActive = null)
    {
        LastOutcome=JumpOutcome.None;
        AttackHopFrame=false;
        GroundConnectorFrame=false;
        Input.ClearControlFailure();
        Input.SetTime(now);
        if (!enabled)
        { Cancel(api, slot, finishApproach); return false; }
        if (Input.LaunchCommitted || !motion.Grounded && _ownsApproach)
        {
            // Keep this traversal stable through landing. A fresh sighting
            // still updates where the next segment should pursue.
            if (enemy.Visible && enemy.Handle == _enemy)
            {
                _lastSeenAt = now;
                if (enemy.VisibleGroundPosition is { } seen) _lastSeen = seen;
            }
            if (Input.LaunchCommitted)
                return ContinueTraversal(api, slot, motion, now, finishApproach, validateLaunch, verifyLanding, canWalkAfterLanding);
            _nativeAirborneApproach = true;
            return false;
        }
        if (motion.Grounded && !_nativeAirborneApproach)
            _lastGroundedApproachHeight = motion.Position.Z;
        var routeFeedback = _ownsApproach && _approachGoal is { } activeGoal
            ? observeRoute?.Invoke(activeGoal) : null;
        bool followingTransition = (_plan?.Jump is not null || _continueAcrossGap) &&
            routeFeedback is NativeTaskFeedback.Following or NativeTaskFeedback.Arrived;
        // Rounding the obstacle on the way to a validated run-up can briefly
        // hide the enemy. Keep that progress for the existing bounded jump window.
        float sightMemory = Input.Active || followingTransition || _nativeAirborneApproach ? MaximumUnseenContinuation :
            enemy.Handle == 0 ? SightGap : SightMemory;
        if (enemy.ConfirmedGone || !enemy.Visible && now - _lastSeenAt > sightMemory && now > _continueAfterLandingUntil)
        {
            Cancel(api, slot, finishApproach);
            return false;
        }
        if (enemy.Handle != 0 && _enemy != enemy.Handle)
        {
            Cancel(api, slot, finishApproach);
            _enemy = enemy.Handle;
        }
        if (enemy.Visible) _lastSeenAt = now;
        if (enemy.Visible && enemy.VisibleGroundPosition is { } observed)
        {
            // Compare with the route's target, since individual sight
            // updates can move just a few units across an entire next deck.
            if ((_plannedTarget ?? _lastSeen) is not { } old ||
                !SearchReturn.Near(old, observed, 48, ParkourNavigation.NativeStepHeight))
            {
                if (Input.WalkingConnector) Input.Cancel(api, slot);
                FinishApproach(api,slot,finishApproach);
                _failedGroundTarget=null;
                // A fresh sighting can invalidate the old waypoints without
                // reconnecting the two decks after the first jump.
                _continueAcrossGap = _continueAcrossGap &&
                    canWalkAfterLanding?.Invoke(motion.Position, observed) == false;
            }
            _lastSeen = observed;
        }
        float approachHeight = Input.Current?.Takeoff.Z ?? motion.Position.Z;
        if (_lastSeen is not { } target)
        {
            CancelMovement(api, slot, finishApproach);
            return false;
        }
        float rise = target.Z - approachHeight;
        if (_nativeAirborneApproach)
        {
            _nativeAirborneApproach = false;
            if (MathF.Abs(motion.Position.Z - _lastGroundedApproachHeight) > ParkourNavigation.NativeStepHeight)
            {
                if (_approachGoal is { } oldGoal && MathF.Abs(motion.Position.Z - oldGoal.Z) > ParkourNavigation.NativeStepHeight)
                    FinishApproach(api,slot,finishApproach);
                _continueAcrossGap = canWalkAfterLanding?.Invoke(motion.Position, target) == false;
                if (_continueAcrossGap || rise > ParkourNavigation.NativeStepHeight)
                    StartLandingContinuation(now);
            }
            _lastGroundedApproachHeight = motion.Position.Z;
        }
        if (approachDisconnected) _continueAcrossGap = true;
        if (Input.WalkingConnector)
            return FollowGroundConnector(api, slot, motion, target, now, finishApproach);
        bool finishingWalk = FollowsGroundRouteTo(target) && _plan?.GroundPath is { Count: > 0 } points &&
            !SearchReturn.Near(motion.Position, points[^1], 24, ParkourNavigation.NativeStepHeight);
        if (rise <= ParkourNavigation.NativeStepHeight && !_continueAcrossGap && !finishingWalk)
        {
            _failedGroundTarget = null;
            CancelMovement(api, slot, finishApproach);
            return false;
        }
        if (Input.Active)
            return ContinueTraversal(api, slot, motion, now, finishApproach, validateLaunch, verifyLanding, canWalkAfterLanding);
        if (!motion.Grounded || api.IsLocked(slot, LockKind.All)) return false;
        Vector3? entryAlignment = null;
        bool advanceWalk = false;
        if(_ownsApproach && _approachGoal is { } currentGoal && routeFeedback==NativeTaskFeedback.Failed)
        {
            if (_plan?.Jump is { } alignJump && ApproachTolerance == 12 &&
                alignJump.AtRunupEntry(currentGoal) && SearchReturn.Near(motion.Position, currentGoal, 32, 12) &&
                canAlignRunup?.Invoke(motion.Position, currentGoal) == true)
            {
                entryAlignment = currentGoal;
                FinishApproach(api,slot,finishApproach, preservePlan:true);
            }
            else if (_plan?.Jump is { } hop && _runup is null && ApproachTolerance == 12 &&
                findRunup(hop) is { } alternate && !SearchReturn.Near(alternate, currentGoal, 12, 12))
            {
                FinishApproach(api,slot,finishApproach, preservePlan:true);
                _runup = alternate;
            }
            else if (_plan is { Status: NavigationStatus.Walk } walk &&
                _waypoint + 1 < (walk.DirectWalkTail ? walk.GroundPath.Count - 1 : walk.GroundPath.Count) &&
                SearchReturn.Near(motion.Position, walk.GroundPath[_waypoint + 1],
                    PlatformJumpInput.GroundConnectorMaxDistance, ParkourNavigation.NativeStepHeight) &&
                canAlignRunup?.Invoke(motion.Position, walk.GroundPath[_waypoint + 1]) == true)
            {
                // Keep the verified corridor when the bot can reach its next
                // native waypoint directly from the actual stalled position.
                FinishApproach(api, slot, finishApproach, preservePlan: true);
                _waypoint++;
                advanceWalk = true;
            }
            else
            {
                if(_plan?.Jump is { } failed)Input.SkipApproach(failed,routeFailure:true);
                else _failedGroundTarget=(target,now+AreaSearchTask.RouteRetryDelay);
                FinishApproach(api,slot,finishApproach);
            }
        }
        if (_failedGroundTarget is { } failedTarget)
        {
            if (now < failedTarget.RetryAt && SearchReturn.Near(target, failedTarget.Position, 16, 16)) return false;
            _failedGroundTarget = null;
        }
        if (_plan?.Status == NavigationStatus.NativeGoal && routeFeedback == NativeTaskFeedback.Arrived &&
            _approachGoal is { } destination && SearchReturn.Near(motion.Position, destination, 24, GroundWaypointHeightTolerance))
            FinishApproach(api, slot, finishApproach);
        if (_plan is null || !advanceWalk && !entryAlignment.HasValue && now >= _nextPlan && !_ownsApproach)
        {
            var next = plan(target, Input);
            if (!ReferenceEquals(next.Jump,_plan?.Jump)) _runup = null;
            _plan = next;
            _plannedTarget = target;
            _waypoint = 0;
            if (next.Status == NavigationStatus.Pending)
            {
                FinishApproach(api,slot,finishApproach, preservePlan: true);
                // After a confirmed landing, let the
                // bounded planner resume on the next server tick while its
                // trace results are warm, without delaying every retry.
                _nextPlan = next.Reason == "planning_budget" && now >= _landingPlanUntil ? now + .0625f : now;
                return false;
            }
            _nextPlan = now + (next.Status == NavigationStatus.NoRoute ? .5f : .125f);
        }
        if(_plan.Status is NavigationStatus.Walk or NavigationStatus.NativeGoal or NavigationStatus.LocalGroundGoal)
        {
            if (_continueAcrossGap && SearchReturn.Near(motion.Position, target, 24, ParkourNavigation.NativeStepHeight) &&
                canWalkAfterLanding?.Invoke(motion.Position, target) == true)
            {
                _continueAcrossGap = false;
                FinishApproach(api,slot,finishApproach);
                return false;
            }
            if(NextWaypoint(motion.Position) is { } waypoint)
            {
                bool preciseApproach = _plan.Status == NavigationStatus.LocalGroundGoal;
                if (preciseApproach || _plan.DirectWalkTail && _waypoint == _plan.GroundPath.Count - 1)
                {
                    // MoveTo can stop early on a short ground adjustment,
                    // or fail to cross a missing final NAV link entirely.
                    float arrival = preciseApproach ? PlatformJumpInput.GroundWaypointArrivalDistance :
                        PlatformJumpInput.GroundConnectorArrivalDistance;
                    if (canAlignRunup?.Invoke(motion.Position, waypoint) == true &&
                        Input.TryStartGroundConnector(api, slot, waypoint, now, arrival))
                    {
                        FinishApproach(api, slot, finishApproach, preservePlan: true, retireUntracked: true);
                        return FollowGroundConnector(api, slot, motion, target, now, finishApproach);
                    }
                    _failedGroundTarget = (target, now + AreaSearchTask.RouteRetryDelay);
                    FinishApproach(api, slot, finishApproach);
                    return false;
                }
                _ownsApproach=moveTo(waypoint);
                _approachGoal=_ownsApproach?waypoint:null;
                // A verified ground leg keeps the engine's movement. Strip its
                // incidental jump input unless the native route is mounting a ladder.
                if (_plan.Status != NavigationStatus.Walk || !_ownsApproach || nativeLadderActive?.Invoke(waypoint) == true)
                    ReleaseApproachJump(api,slot);
                else if (_approachJumpSuppression <= 0)
                    _approachJumpSuppression = Input.StartGroundApproachSuppression(api,slot);
            }
            return false;
        }
        if (_plan.Status != NavigationStatus.Jump || _plan.Jump is not { } jump)
        {
            FinishApproach(api,slot,finishApproach, preservePlan:true);
            return false;
        }
        if (now < _retryApproachInputAt) return false;

        var runupEntry = _runup ?? jump.Entry ?? jump.Takeoff;
        if (Input.NeedsReposition(jump))
        {
            // The recorded pawn may already have been running at the first
            // sample. After a failed runup, use the verified extra ground
            // behind that sample while keeping takeoff and air inputs fixed.
            if (_runup is null && jump.Controls is { Count: > 0 } && jump.NeedsRunup &&
                ApproachTolerance == 12 && SearchReturn.Near(motion.Position, runupEntry, 32, 12) &&
                now >= _nextAlignmentCheck)
            {
                _nextAlignmentCheck = now + .125f;
                if (findRunup(jump) is { } farther && jump.RunupProgress(farther) <= jump.RunupProgress(runupEntry) - 16)
                {
                    _runup = runupEntry = farther;
                    entryAlignment = null;
                }
            }
            if (SearchReturn.Near(motion.Position, runupEntry, 12, 12)) Input.Repositioned(jump);
        }
        bool ready = jump.ReadyToJump(motion.Position, motion.Velocity) || validateLaunch is not null &&
            jump.CanCheckProjectedLaunch(motion.Position, motion.Velocity);
        bool atRunup = jump.NeedsRunup ? jump.AtRunupEntry(motion.Position) : jump.WithinRunup(motion.Position);
        var forwardSpeed = Vector2.Dot(motion.Velocity, jump.LaunchDirection);
        var lateralSpeed = motion.Velocity - jump.LaunchDirection * forwardSpeed;
        bool badRunupMomentum = jump.NeedsRunup && (forwardSpeed < -40 ||
            lateralSpeed.LengthSquared() > MathF.Max(50 * 50, jump.LaunchVelocity.LengthSquared() * .25f));
        // A landing can already be beside the resolved runway while the
        // graph still has an earlier NAV anchor ahead of the takeoff.
        // Approach the entry directly only when the actual ground lane is clear.
        if (!ready && (!atRunup || badRunupMomentum) && entryAlignment is null &&
            (_runup ?? jump.Entry) is { } entry && jump.AtRunupEntry(entry) &&
            SearchReturn.Near(motion.Position, entry, 32, 12) && now >= _nextAlignmentCheck)
        {
            _nextAlignmentCheck = now + .125f;
            if (canAlignRunup?.Invoke(motion.Position, entry) == true) entryAlignment = entry;
        }
        if (entryAlignment.HasValue || !Input.NeedsReposition(jump) && (ready || atRunup && hasRunup(jump)))
        {
            var started = Input.TryStart(api, slot, jump, motion.Position, motion.Yaw, true, now,
                verifiedRunup: !ready, entryAlignment: entryAlignment);
            if (started == JumpOutcome.Started)
            {
                if (entryAlignment.HasValue) Input.Repositioned(jump);
                // Retire the native route before the first owned input frame,
                // including a regional-search goal inherited at the entry.
                FinishApproach(api,slot,finishApproach, preservePlan:true, retireUntracked:true);
                return ContinueTraversal(api, slot, motion, now, finishApproach, validateLaunch, verifyLanding, canWalkAfterLanding);
            }
            if (started == JumpOutcome.Rejected)
            {
                LastOutcome = started;
                _retryApproachInputAt = now + ApproachInputRetryDelay;
                FinishApproach(api,slot,finishApproach, retireUntracked:true);
                return true;
            }
        }
        var goal = _runup ?? NextWaypoint(motion.Position) ?? jump.Entry ?? jump.Takeoff;
        if (SearchReturn.Near(motion.Position, goal, 12, 12) && !ready)
        {
            _runup ??= findRunup(jump);
            if (_runup is not { } alternate)
            {
                Input.SkipApproach(jump);
                _plan = null;
                FinishApproach(api,slot,finishApproach);
                return false;
            }
            goal = alternate;
        }
        _ownsApproach = moveTo(goal);
        _approachGoal = _ownsApproach ? goal : null;
        // Native MoveTo can select a ladder in the same call. Its mount
        // may need Jump before the pawn actually reports MOVETYPE_LADDER.
        if (!_ownsApproach || nativeLadderActive?.Invoke(goal) == true)
        {
            ReleaseApproachJump(api,slot);
            return false;
        }
        // Keep native steering and reserve Jump for the checked takeoff.
        if (_approachJumpSuppression <= 0)
            _approachJumpSuppression = Input.StartApproachSuppression(api,slot,jump);
        if (_approachJumpSuppression <= 0)
        {
            LastOutcome = JumpOutcome.Rejected;
            // A refused input token says nothing about the route. Retry at
            // a bounded cadence even if no regional movement is possible.
            _retryApproachInputAt = now + ApproachInputRetryDelay;
            _nextPlan = _retryApproachInputAt;
            FinishApproach(api,slot,finishApproach,preservePlan:true);
            return false;
        }
        return false;
    }

    private Vector3? NextWaypoint(Vector3 position)
    {
        var points = _plan!.GroundPath;
        if (points.Count == 0) return null;
        // Once reached, a waypoint stays complete for this route even after
        // the bot moves out of its arrival radius toward the next one.
        while (_waypoint < points.Count - 1)
        {
            int tolerance = _plan.DirectWalkTail && _waypoint == points.Count - 2 ? 12 : 24;
            if (!SearchReturn.Near(position, points[_waypoint], tolerance, GroundWaypointHeightTolerance)) break;
            _waypoint++;
        }
        return points[_waypoint];
    }

    private bool FollowGroundConnector(IBotControllerApi api, int slot, SmarterMotion motion, Vector3 target,
        float now, Action finishApproach)
    {
        GroundConnectorFrame = true;
        bool preciseApproach = _plan?.Status == NavigationStatus.LocalGroundGoal;
        var outcome = Input.UpdateGroundConnector(api, slot, motion.Position, motion.Velocity, motion.Yaw, motion.Grounded, now);
        if (outcome == GroundConnectorOutcome.Following) return true;
        if (outcome == GroundConnectorOutcome.Arrived && !preciseApproach) _continueAcrossGap = false;
        if (outcome == GroundConnectorOutcome.Failed)
            _failedGroundTarget = (target, now + AreaSearchTask.RouteRetryDelay);
        FinishApproach(api, slot, finishApproach);
        // The next tick replans from the real closer position instead of
        // issuing an unverified MoveTo toward the old elevated target.
        return preciseApproach && outcome == GroundConnectorOutcome.Arrived;
    }

    private bool ContinueTraversal(IBotControllerApi api, int slot, SmarterMotion motion, float now,
        Action finishApproach, Func<PlatformJump,Vector3,Vector2,JumpLaunchStatus>? validateLaunch,
        Func<PlatformJump,Vector3,bool>? verifyLanding, Func<Vector3,Vector3,bool>? canWalkAfterLanding)
    {
        AttackHopFrame = Input.Current?.AttackOnly == true;
        LastOutcome = Input.Update(api, slot, Input.Current, motion.Position, motion.Velocity,
            motion.Yaw, motion.Grounded, now, validateLaunch, verifyLanding);
        if (Input.ControlFailure is not null) _retryApproachInputAt = now + ApproachInputRetryDelay;
        // Native perception can lose the handle during the owned jump. Plan
        // the next leg from the actual landing using only that earlier sighting.
        if (!AttackHopFrame && LastOutcome == JumpOutcome.Landed && _lastSeen is { } target)
        {
            float rise = target.Z - motion.Position.Z;
            _continueAcrossGap = canWalkAfterLanding?.Invoke(motion.Position, target) == false;
            if (_continueAcrossGap || rise > ParkourNavigation.NativeStepHeight)
                StartLandingContinuation(now);
        }
        if (!Input.Active) FinishApproach(api,slot,finishApproach);
        // Keep the observed landing frame with this traversal. The next
        // frame can pursue the current enemy or search around last contact.
        return true;
    }

    public bool TryStartAttackHop(IBotControllerApi api, int slot, SmarterMotion motion, PlatformJump hop, float now,
        Action finishApproach, Func<PlatformJump, Vector3, Vector2, JumpLaunchStatus> validateLaunch)
    {
        if (Input.TryStart(api, slot, hop, motion.Position, motion.Yaw, motion.Grounded, now) != JumpOutcome.Started)
            return false;
        _continueAcrossGap = false;
        _continueAfterLandingUntil = float.NegativeInfinity;
        _landingPlanUntil = float.NegativeInfinity;
        FinishApproach(api, slot, finishApproach, retireUntracked: true);
        return ContinueTraversal(api, slot, motion, now, finishApproach, validateLaunch, null, null);
    }

    private void StartLandingContinuation(float now)
    {
        _continueAfterLandingUntil = MathF.Min(now + LandingContinuation, _lastSeenAt + MaximumUnseenContinuation);
        _landingPlanUntil = MathF.Min(now + LandingPlanningWindow, _continueAfterLandingUntil);
    }

    public void ReconsiderRoutesAfterSearchArrival()
    {
        _failedGroundTarget=null;
        Input.ReconsiderRouteFailures();
        _plan=null;_plannedTarget=null;_waypoint=0;_nextPlan=0;
    }
    public void YieldToCombat(IBotControllerApi api,int slot,SmarterEnemy enemy,float now,Action finishApproach)
    {
        LastOutcome=JumpOutcome.None;
        AttackHopFrame=false;
        GroundConnectorFrame=false;
        _failedGroundTarget=null;
        _continueAfterLandingUntil=float.NegativeInfinity;
        _landingPlanUntil=float.NegativeInfinity;
        _continueAcrossGap=false;
        if(enemy.Visible)
        {
            if(_enemy!=enemy.Handle){_lastSeen=null;_enemy=enemy.Handle;}
            _lastSeenAt=now;
            if(enemy.VisibleGroundPosition is { } observed)_lastSeen=observed;
        }
        Input.Cancel(api,slot);
        FinishApproach(api,slot,finishApproach,retireUntracked:true);
    }
    public void Suspend(IBotControllerApi api,int slot)
    {
        LastOutcome=JumpOutcome.None;
        // A foreign All lock owns this frame. Drop our old approach without
        // issuing a native stop or unlocking that owner's lease. Perception
        // survives so a resumed airborne frame cannot retain a detached goal.
        CancelMovement(api,slot,()=>{},releaseAiLock:false);
    }
    public void YieldLadder(IBotControllerApi api,int slot)
    {
        ReleaseApproachJump(api,slot);
        if(OwnsInput)CancelMovement(api,slot,()=>{});
    }
    public void Cancel(IBotControllerApi api, int slot, Action finishApproach, bool releaseAiLock = true)
    {
        CancelMovement(api, slot, finishApproach, releaseAiLock);
        _enemy = 0;
        _lastSeen = null;
        _lastSeenAt = float.NegativeInfinity;
        _continueAfterLandingUntil = float.NegativeInfinity;
        _landingPlanUntil = float.NegativeInfinity;
        _continueAcrossGap = false;
        _failedGroundTarget=null;
    }

    private void CancelMovement(IBotControllerApi api, int slot, Action finishApproach, bool releaseAiLock = true)
    {
        Input.Cancel(api, slot, releaseAiLock);
        FinishApproach(api,slot,finishApproach);
    }

    private void ReleaseApproachJump(IBotControllerApi api,int slot)
    {
        if (_approachJumpSuppression > 0) api.CancelUsercmdSuppression(slot,_approachJumpSuppression);
        _approachJumpSuppression = 0;
    }

    private void FinishApproach(IBotControllerApi api,int slot,Action finishApproach, bool preservePlan=false, bool retireUntracked=false)
    {
        ReleaseApproachJump(api,slot);
        if (_ownsApproach || retireUntracked) finishApproach();
        _ownsApproach = false;
        _nativeAirborneApproach = false;
        _approachGoal = null;
        _runup = null;
        if(!preservePlan){_plan = null;_plannedTarget = null;_waypoint = 0;_nextPlan = 0;}
    }
}
