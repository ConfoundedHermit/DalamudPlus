#include <atomic>
#include <cstdint>

#include "reshade_startup.h"

// Borrowed SDK objects pass through unchanged. The bridge never calls into ReShade.
namespace reshade::api {
    struct command_list;
    struct command_queue;
    struct effect_runtime;
    struct rect;
    struct swapchain;
}

namespace {
    // ReShade resolves the module containing a callback again during dispatch. Keep the
    // entry point in Dalamud.Boot even when the managed receiver changes or detaches.
    template<uint32_t Event, typename... Args>
    void* bind_event(void* address) {
        using callback = void(__cdecl*)(Args...);
        static_assert(std::atomic<callback>::is_always_lock_free);
        static constinit std::atomic<callback> target{};

        callback empty = nullptr;
        if (address && !target.compare_exchange_strong(empty, reinterpret_cast<callback>(address), std::memory_order_release))
            return nullptr;

        const callback forward = [](Args... args) {
            // The native registration can precede CLR startup, or remain inert on a mismatch.
            if (const auto receiver = target.load(std::memory_order_acquire))
                receiver(args...);
        };
        return reinterpret_cast<void*>(forward);
    }
}

void* reshade::event_entry(uint32_t event_id, void* callback) noexcept {
    using namespace reshade::api;
    static_assert(sizeof(bool) == 1);
    switch (event_id) {
        case 6: return bind_event<6, swapchain*, bool>(callback); // init_swapchain
        case 8: return bind_event<8, swapchain*, bool>(callback); // destroy_swapchain
        case 9: return bind_event<9, effect_runtime*>(callback); // init_effect_runtime
        case 10: return bind_event<10, effect_runtime*>(callback); // destroy_effect_runtime
        case 72: return bind_event<72, command_queue*, command_list*>(callback); // execute_command_list
        case 74: // present
            return bind_event<74, command_queue*, swapchain*, const rect*, const rect*, uint32_t, const rect*>(callback);
        case 75: return bind_event<75, effect_runtime*>(callback); // reshade_present
        case 81: return bind_event<81, effect_runtime*>(callback); // reshade_overlay
        default: return nullptr;
    }
}

// Each event owns one immutable, process-lifetime managed callback, including on partial registration.
extern "C" __declspec(dllexport) void* __cdecl BootReShadeBindEvent(uint32_t event_id, void* callback) noexcept {
    return callback ? reshade::event_entry(event_id, callback) : nullptr;
}
