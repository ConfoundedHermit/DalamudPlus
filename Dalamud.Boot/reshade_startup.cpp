#include "reshade_startup.h"

#include <atomic>
#include <filesystem>
#include <fstream>

#include <Windows.h>
#include <processsnapshot.h>
#include <nlohmann/json.hpp>

#include "globals.h"
#include "reshade_module.h"
#include "reshade_startup_window.h"
#include "utils.h"

namespace {
    std::atomic_flag attempted{};
    std::atomic<HMODULE> completed{};
    const reshade::build* registered_build;

    bool default_mode(const char* path) {
        if (!*path)
            return false;

        const std::filesystem::path file(unicode::convert<std::wstring>(path));
        if (!std::filesystem::exists(file))
            return true;

        std::ifstream stream(file, std::ios::binary);
        const auto settings = nlohmann::json::parse(stream, nullptr, false);
        if (!settings.is_object())
            return false;

        const auto it = settings.find("ReShadeHandlingModeV2");
        return it == settings.end() || (it->is_number_integer() && *it == 0);
    }

    bool known_layout(HMODULE ntdll) {
        if (!ntdll || GetProcAddress(ntdll, "wine_get_version"))
            return false;

        // SameTebFlags is private. Require a known x64 layout and verify the primary
        // thread's flags too. Refuse unknown OS builds and incomplete enumerations.
        const auto version = utils::loaded_module(ntdll).get_file_version();
        if (!version || version->get().dwFileVersionMS != MAKELONG(0, 10))
            return false;
        switch (HIWORD(version->get().dwFileVersionLS)) {
            case 19041: case 22621: case 26100:
                return true;
            default:
                return false;
        }
    }

    // Windows can already have dedicated loader workers for mapping imports.
    // Never admit general thread pool workers, even when idle or starting in ntdll.
    bool only_loader_workers(HMODULE ntdll) {
        HPSS snapshot;
        if (PssCaptureSnapshot(GetCurrentProcess(), PSS_CAPTURE_THREADS, 0, &snapshot) != ERROR_SUCCESS)
            return false;

        bool primary = false;
        HPSSWALK marker;
        DWORD status = PssWalkMarkerCreate(nullptr, &marker);
        if (status == ERROR_SUCCESS) {
            PSS_THREAD_ENTRY thread{};
            while ((status = PssWalkSnapshot(snapshot, PSS_WALK_THREADS, marker, &thread, sizeof(thread))) == ERROR_SUCCESS) {
                constexpr size_t same_teb_flags = 0x17ee;
                constexpr USHORT initial_thread = 0x400, ran_process_init = 0x20, loader_worker = 0x2000;
                USHORT flags;
                if (thread.ProcessId != GetCurrentProcessId() || !thread.TebBaseAddress ||
                    !ReadProcessMemory(GetCurrentProcess(), static_cast<BYTE*>(thread.TebBaseAddress) + same_teb_flags,
                                       &flags, sizeof(flags), nullptr))
                    break;

                if (thread.ThreadId == GetCurrentThreadId()) {
                    if (flags != (initial_thread | ran_process_init))
                        break;
                    primary = true;
                } else if (flags != loader_worker || !utils::loaded_module(ntdll).owns_address(thread.Win32StartAddress)) {
                    break;
                }
            }
            PssWalkMarkerFree(marker);
        }
        PssFreeSnapshot(GetCurrentProcess(), snapshot);
        return primary && status == ERROR_NO_MORE_ITEMS;
    }
}

const char* reshade::register_at_entrypoint(const char* configuration_path) noexcept try {
    constexpr auto unsafe_start = "no exclusive native startup";
    if (attempted.test_and_set() || !configuration_path)
        return unsafe_start;

    auto module = find_module();
    if (!module.handle)
        return "no unique supported Full module";
    if (!default_mode(configuration_path))
        return "default handling unavailable or disabled";

    for (const auto& listener : events) {
        if (!listener.entry || !utils::loaded_module(g_hModule).owns_address(listener.entry))
            return "invalid event entry point";
    }

    HMODULE retained;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(events.front().entry), &retained))
        return "could not retain Boot";
    module_reference boot(retained, FreeLibrary);
    const auto ntdll = GetModuleHandleW(L"ntdll.dll");
    if (retained != g_hModule || !known_layout(ntdll))
        return unsafe_start;

    // All module discovery, hashing, configuration and callback preparation precede
    // this guard. The pinned registration calls support use during DLL initialization.
    const startup_window window(ntdll);
    if (!window || !only_loader_workers(ntdll))
        return unsafe_start;

    // No game code, message pump, thread creation, CLR or DXGI calls between the
    // owner check and completion. The qualified SDK calls run synchronously here.
    if (!module.register_addon(retained, module.binding->api))
        return "add-on registration failed";

    // ReShade now owns this registration, even if a later callback cannot be published.
    const auto owner = boot.release();
    const auto image = module.handle.release();
    for (const auto& listener : events)
        module.register_event(owner, listener.id, listener.entry);

    registered_build = module.binding;
    completed.store(image, std::memory_order_release);
    return "registered inert callbacks at the native entrypoint";
} catch (...) {
    return "registration failed";
}

// The managed side verifies swap chain order after NvPresent loads. This only arms
// our entry points and never changes ReShade's live listener registry.
extern "C" __declspec(dllexport) int __cdecl BootReShadeBindLate(
    HMODULE module, void* present, void* resize, void* const* callbacks) noexcept {
    return module && completed.load(std::memory_order_acquire) == module &&
        registered_build->matches_proxy(module, present, resize) && reshade::bind_callbacks(callbacks);
}
