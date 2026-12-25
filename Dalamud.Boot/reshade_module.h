#pragma once

#include <cstdint>
#include <memory>
#include <string_view>
#include <Windows.h>

namespace reshade {
    using module_reference = std::unique_ptr<std::remove_pointer_t<HMODULE>, decltype(&FreeLibrary)>;

    struct build {
        DWORD size;
        std::string_view sha256;
        uint32_t api;
        DWORD addon_rva;
        DWORD event_rva;
        DWORD present_rva;
        DWORD resize_rva;

        bool matches_proxy(HMODULE image, void* present, void* resize) const noexcept;
    };

    struct verified_module {
        module_reference handle{nullptr, FreeLibrary};
        const build* binding;
        bool (__cdecl *register_addon)(HMODULE, uint32_t);
        void (__cdecl *register_event)(HMODULE, uint32_t, void*);
    };

    // The caller keeps this reference for the lifetime of any published callbacks.
    verified_module find_module();
}
