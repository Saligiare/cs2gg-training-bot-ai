#pragma once

#include <atomic>
#include <cstdint>

namespace cs2bc::input_injector {

class UsercmdHookReadiness
{
    static constexpr int64_t kRetryMilliseconds = 250;
    std::atomic<bool> ready{ false };
    std::atomic_flag installing{};
    std::atomic<int64_t> retryAt{ 0 };
    std::atomic<const char*> lastFailure{ nullptr };

  public:
    bool Ready() const { return ready.load(std::memory_order_acquire); }

    const char* Failure() const
    {
        const char* reason = lastFailure.load(std::memory_order_acquire);
        return reason ? reason : "command_hook_not_ready";
    }

    template <typename Install> void TryInstall(int64_t now, Install install)
    {
        if (Ready() || now < retryAt.load(std::memory_order_relaxed) || installing.test_and_set(std::memory_order_acquire))
            return;
        if (!Ready() && now >= retryAt.load(std::memory_order_relaxed))
        {
            if (const char* failure = install())
            {
                lastFailure.store(failure, std::memory_order_release);
                retryAt.store(now + kRetryMilliseconds, std::memory_order_relaxed);
            }
            else
                ready.store(true, std::memory_order_release);
        }
        installing.clear(std::memory_order_release);
    }

    // Called after the discovery hook is removed and its callbacks drain.
    void Reset()
    {
        ready.store(false, std::memory_order_release);
        retryAt.store(0, std::memory_order_relaxed);
        lastFailure.store(nullptr, std::memory_order_release);
    }
};

} // namespace cs2bc::input_injector
