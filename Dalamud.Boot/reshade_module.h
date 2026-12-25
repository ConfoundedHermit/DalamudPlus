#pragma once

#include <cstdint>
#include <memory>
#include <Windows.h>

namespace reshade {
    using module_reference = std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)>;

    struct verified_module {
        module_reference handle{nullptr, FreeLibrary};
        bool (__cdecl *register_addon)(HMODULE, uint32_t);
        void (__cdecl *register_event)(HMODULE, uint32_t, void*);
    };

    // The caller keeps this reference for the lifetime of any published callbacks.
    verified_module find_module();
    bool matches_proxy(HMODULE image, const void* proxy, const void* present, const void* resize) noexcept;
}
