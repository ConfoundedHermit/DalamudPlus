#include "reshade_startup.h"

#include <atomic>

// Borrowed SDK objects pass through unchanged. The bridge never calls into ReShade.
namespace reshade::api {
    struct command_list;
    struct command_queue;
    struct effect_runtime;
    struct rect;
    struct swapchain;
}

namespace {
    using callback_table = std::array<void*, reshade::events.size()>;
    std::atomic<const callback_table*> targets{};

    // ReShade resolves callback ownership again during dispatch. Keep each entry
    // point in Dalamud.Boot, even before the CLR starts or after a receiver detaches.
    template<size_t Index, typename... Args>
    void __cdecl forward_event(Args... args) {
        using callback = void(__cdecl*)(Args...);
        if (const auto table = targets.load(std::memory_order_acquire))
            reinterpret_cast<callback>((*table)[Index])(args...);
    }
}

namespace reshade {
    using namespace api;
    static_assert(sizeof(bool) == 1);

    // Array order is the BootReShadeBindLateV2 ABI. Never subscribe to overlay.
    const std::array<event, 7> events{{
        {6, reinterpret_cast<void*>(&forward_event<0, swapchain*, bool>)}, // init_swapchain
        {8, reinterpret_cast<void*>(&forward_event<1, swapchain*, bool>)}, // destroy_swapchain
        {9, reinterpret_cast<void*>(&forward_event<2, effect_runtime*>)}, // init_effect_runtime
        {10, reinterpret_cast<void*>(&forward_event<3, effect_runtime*>)}, // destroy_effect_runtime
        {72, reinterpret_cast<void*>(&forward_event<4, command_queue*, command_list*>)}, // execute_command_list
        {74, reinterpret_cast<void*>(&forward_event<5, command_queue*, swapchain*, const rect*, const rect*, uint32_t, const rect*>)}, // present
        {75, reinterpret_cast<void*>(&forward_event<6, effect_runtime*>)}, // reshade_present
    }};

    bool bind_callbacks(void* const* callbacks) noexcept {
        if (!callbacks)
            return false;

        callback_table requested;
        for (size_t i = 0; i < requested.size(); ++i) {
            requested[i] = callbacks[i];
            if (!requested[i])
                return false;
        }

        // The first complete set wins. Publish all seven process-lifetime targets
        // together and allow reattachment only to the same managed entry points.
        static const auto installed = requested;
        if (installed != requested)
            return false;

        targets.store(&installed, std::memory_order_release);
        return true;
    }
}
