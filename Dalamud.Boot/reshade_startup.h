#pragma once

#include <array>
#include <cstdint>

namespace reshade {
    struct event {
        uint32_t id;
        void* entry;
    };

    extern const std::array<event, 7> events;
    bool bind_callbacks(void* const* callbacks) noexcept;

    // Called once before starting the CLR. A null path closes the opportunity.
    const char* register_at_entrypoint(const char* configuration_path) noexcept;
}
