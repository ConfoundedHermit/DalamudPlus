#pragma once

#include <cstdint>

namespace reshade {
    void* event_entry(uint32_t event_id, void* callback = nullptr) noexcept;
    const char* registration_status(uint32_t result) noexcept;
}

// Called once by Boot before starting the CLR. A null path closes the opportunity.
extern "C" __declspec(dllexport) uint32_t __cdecl BootReShadeRegisterAtEntryPoint(const char* configuration_path) noexcept;
