// Verbatim production command merger after applying botcontroller/jump-pulse.patch.
// XBribo/CS2-Bot-Controller a46b15a865c135a95f44688bd964da478f83a51a src/features/recorder/InputInjector.cpp
// License: see licenses/BotController-AGPL3.txt in the runtime bundle.
// Composes command input under one state lock.
bool ApplyUsercmdControls(int slot, PlayerCommand& pc, CBaseUserCmdPB& base, uint64_t previousHeld)
{
    uint64_t states[3] = { pc.buttonstates.m_pButtonStates[0], pc.buttonstates.m_pButtonStates[1], pc.buttonstates.m_pButtonStates[2] };
    UsercmdControlState forced{};
    UsercmdMovement movement{};
    uint64_t suppressed = 0;
    bool moving = false;
    bool pulsePending;
    {
        std::scoped_lock lock(g_usercmdInjectionMutex);
        const int64_t nowMs = MonotonicMilliseconds();
        auto& injections = g_usercmdInjections[slot];
        for (auto it = injections.begin(); it != injections.end();)
        {
            if (it->phase == UsercmdInjectionPhase::PendingRelease ||
                (it->phase == UsercmdInjectionPhase::Holding && nowMs >= it->expiresAtMs))
            {
                it = injections.erase(it);
                continue;
            }
            forced.mask |= it->buttonMask;
            forced.held |= it->buttonMask;
            if (it->phase == UsercmdInjectionPhase::PendingPress)
            {
                it->expiresAtMs = nowMs + it->durationMs;
                it->phase = it->durationMs == 0 ? UsercmdInjectionPhase::PendingRelease : UsercmdInjectionPhase::Holding;
            }
            ++it;
        }

        const auto& movements = g_usercmdMovements[slot];
        moving = !movements.empty();
        if (moving)
        {
            movement = movements.back();
            if (movement.sourceYaw && base.has_viewangles())
                jump_pulse::RebaseMovement(movement.forwardMove, movement.leftMove, *movement.sourceYaw, base.viewangles().y());
            uint64_t held = 0;
            if (movement.forwardMove > 0.0F) held |= kInForward;
            else if (movement.forwardMove < 0.0F)
                held |= kInBack;
            if (movement.leftMove > 0.0F) held |= kInMoveLeft;
            else if (movement.leftMove < 0.0F)
                held |= kInMoveRight;
            forced.mask |= kMovementButtonMask;
            forced.held = (forced.held & ~kMovementButtonMask) | held;
        }

        auto& suppressions = g_usercmdSuppressions[slot];
        std::erase_if(suppressions, [nowMs](const auto& suppression) {
            return !suppression.persistent && nowMs >= suppression.expiresAtMs;
        });
        for (const auto& suppression : suppressions)
            suppressed |= suppression.buttonMask;
        forced.mask |= suppressed;
        forced.held &= ~suppressed;

        auto& previousMask = g_controlledButtons[slot];
        const uint64_t rawInitial = states[0] ^ states[1];
        const uint64_t rejoin = (rawInitial ^ previousHeld) & previousMask & ~forced.mask;
        // Button planes encode final hold and a two-bit transition count.
        states[2] |= states[1] & rejoin;
        states[1] ^= rejoin;
        states[0] = (states[0] & ~forced.mask) | forced.held;
        states[1] = (states[1] & ~forced.mask) | ((previousHeld ^ forced.held) & forced.mask);
        states[2] &= ~forced.mask;
        previousMask = forced.mask;
        pulsePending = g_jumpPulses[slot].id != 0 && !g_jumpPulses[slot].written;
        RefreshUsercmdWorkSlot(slot);
    }

    CInButtonStatePB* buttons = base.mutable_buttons_pb();
    buttons->set_buttonstate1(states[0]);
    buttons->set_buttonstate2(states[1]);
    buttons->set_buttonstate3(states[2]);
    std::copy_n(states, 3, pc.buttonstates.m_pButtonStates);
    if ((suppressed & (1ULL << 0)) != 0) pc.set_attack1_start_history_index(-1);
    if ((suppressed & (1ULL << 11)) != 0) pc.set_attack2_start_history_index(-1);

    if (moving)
    {
        if ((movement.forwardMove > 0.0F && (suppressed & kInForward) != 0) || (movement.forwardMove < 0.0F && (suppressed & kInBack) != 0))
            movement.forwardMove = 0.0F;
        if ((movement.leftMove > 0.0F && (suppressed & kInMoveLeft) != 0) || (movement.leftMove < 0.0F && (suppressed & kInMoveRight) != 0))
            movement.leftMove = 0.0F;
        base.set_forwardmove(movement.forwardMove);
        base.set_leftmove(movement.leftMove);
    }

    for (auto& step : *base.mutable_subtick_moves())
    {
        const uint64_t button = step.button();
        if ((button & forced.mask) != 0)
        {
            const uint64_t remaining = button & ~forced.mask;
            step.set_button(remaining);
            if (remaining == 0)
            {
                step.clear_pressed();
                step.clear_analog_forward_delta();
                step.clear_analog_left_delta();
            }
        }
        if (moving)
        {
            step.clear_analog_forward_delta();
            step.clear_analog_left_delta();
        }
    }
    return pulsePending;
}
