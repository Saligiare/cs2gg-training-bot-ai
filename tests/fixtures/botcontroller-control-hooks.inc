// Verbatim control hooks from the same pinned BotController commit.
struct UsercmdWork
{
    bool injection;
    bool suppression;
    bool movement;
};
UsercmdWork GetUsercmdWork(int slot)
{
    if (!ValidSlotIndex(slot)) return {};

    std::scoped_lock lock(g_usercmdInjectionMutex);
    return { !g_usercmdInjections[slot].empty(), !g_usercmdSuppressions[slot].empty(), !g_usercmdMovements[slot].empty() };
}
KHook::Return<void> HookedPlayerRunCommand(void* services, void* cmd) noexcept
{
    if (!motion_recorder::HasAnyRecording() && !motion_recorder::HasAnyReplay() && g_usercmdWorkSlots.load(std::memory_order_acquire) == 0)
        return { KHook::Action::Ignore };
    int slot = pawn_binding::ServicesToSlot(services);
    auto* boundary = FindPhysicsFrame(slot);
    bool recording = boundary && boundary->recording && motion_recorder::IsRecording(slot);
    bool replaying = boundary && boundary->replaying && motion_recorder::IsReplaying(slot);
    const auto [hasUsercmdInjection, hasUsercmdSuppression, hasUsercmdMovement] = replaying ? UsercmdWork{} : GetUsercmdWork(slot);

    if (cmd && (recording || replaying || hasUsercmdInjection || hasUsercmdSuppression || hasUsercmdMovement))
    {
        // Compiler computes the multiple-inheritance adjust here.
        auto* pc = reinterpret_cast<PlayerCommand*>(cmd);
        CBaseUserCmdPB* base = pc->mutable_base();

        if (recording) CaptureUserCommand(slot, services, pc, base);

        if (replaying) ApplyReplayUserCommand(slot, services, pc, base);

        if (hasUsercmdSuppression && !replaying) ApplyUsercmdSuppressions(slot, pc, base);
        if (hasUsercmdInjection && !replaying) ApplyUsercmdInjections(slot, pc, base);
        if (hasUsercmdMovement && !replaying) ApplyUsercmdMovement(slot, pc, base);
    }

    return { KHook::Action::Ignore };
}
KHook::Return<void> HookedUpdate(void* bot) noexcept
{
    int slot = CCSBotToSlot(bot);
    if (slot >= 0 && slot < 64)
    {
        std::scoped_lock lk(g_slotToBotMu);
        g_slotToBot[slot] = bot;
    }
    if (slot >= 0 && (bot_controller_state::GetAll(slot) || motion_recorder::IsReplaying(slot)))
    {
        const uint8_t ticked = 1;
        WriteField(bot, tg::g_botAiTickedFlag, ticked);
        return { KHook::Action::Supersede };
    }
    return { KHook::Action::Ignore };
}
KHook::Return<void> HookedUpkeep(void* bot) noexcept
{
    if (!bot_controller_state::HasAnyLock() && !motion_recorder::HasAnyReplay()) return { KHook::Action::Ignore };
    int slot = CCSBotToSlot(bot);
    if (slot >= 0 && motion_recorder::IsReplaying(slot)) return { KHook::Action::Supersede };
    if (slot >= 0 && (bot_controller_state::GetAll(slot) || bot_controller_state::GetAim(slot)))
    {
        return { KHook::Action::Supersede };
    }
    return { KHook::Action::Ignore };
}
