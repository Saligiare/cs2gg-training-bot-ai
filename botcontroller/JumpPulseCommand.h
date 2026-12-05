#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>

namespace cs2bc::input_injector::jump_pulse {
constexpr uint64_t kButton = 1ULL << 1;

// Keep the authored movement in world space if native aiming turns the bot
// between the training tick and the final command.
inline void RebaseMovement(float& forward, float& left, float sourceYaw, float commandYaw)
{
    if (!std::isfinite(commandYaw) || sourceYaw == commandYaw) return;
    constexpr float kRadians = 0.017453292519943295F;
    const float radians = (commandYaw - sourceYaw) * kRadians;
    const float cosine = std::cos(radians);
    const float sine = std::sin(radians);
    const float rotatedForward = forward * cosine + left * sine;
    const float rotatedLeft = left * cosine - forward * sine;
    const float scale = std::max({1.0F, std::abs(rotatedForward), std::abs(rotatedLeft)});
    forward = rotatedForward / scale;
    left = rotatedLeft / scale;
}

// CS2KZ writes matching button planes and ordered subtick events. Keep the
// other button, analog, and view fields produced by this controller.
template <typename ButtonWord, typename Command>
void Write(ButtonWord* states, Command& command, bool previouslyHeld, float when)
{
    states[0] &= ~kButton;
    states[1] = (states[1] & ~kButton) | (previouslyHeld ? kButton : 0);
    states[2] = (states[2] & ~kButton) | (previouslyHeld ? 0 : kButton);

    auto* buttons = command.mutable_buttons_pb();
    buttons->set_buttonstate1(states[0]);
    buttons->set_buttonstate2(states[1]);
    buttons->set_buttonstate3(states[2]);

    int insertion = command.subtick_moves_size();
    for (int index = 0; index < command.subtick_moves_size(); ++index)
    {
        auto* step = command.mutable_subtick_moves(index);
        if ((step->button() & kButton) != 0)
        {
            step->set_button(step->button() & ~kButton);
            if (step->button() == 0) step->clear_pressed();
        }
        if (insertion == command.subtick_moves_size() && step->when() > when) insertion = index;
    }
    const auto insert = [&](bool pressed)
    {
        auto* step = command.add_subtick_moves();
        step->set_when(when);
        step->set_button(kButton);
        step->set_pressed(pressed);
        auto* moves = command.mutable_subtick_moves();
        for (int index = moves->size() - 1; index > insertion; --index)
            moves->SwapElements(index, index - 1);
        ++insertion;
    };
    if (!previouslyHeld) insert(true);
    insert(false);
}
} // namespace cs2bc::input_injector::jump_pulse
