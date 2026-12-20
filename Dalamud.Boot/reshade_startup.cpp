#include "reshade_startup.h"

#include <array>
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
    enum result : uint32_t { unavailable, registered, no_selection, unsafe_start, failed };
    enum selection : int32_t { automatic = 0, present = 2, overlay = 3 };

    std::atomic_flag attempted{};
    std::atomic_bool unsafe_startup{};
    std::atomic<HMODULE> completed{};
    uint32_t registered_api;
    int32_t registered_mode;

    result refuse_unsafe_start() noexcept {
        unsafe_startup.store(true);
        return unsafe_start;
    }

    int32_t read_mode(const char* path) {
        if (!*path)
            return -1;

        const std::filesystem::path file(unicode::convert<std::wstring>(path));
        if (!std::filesystem::exists(file))
            return automatic;

        std::ifstream stream(file, std::ios::binary);
        const auto settings = nlohmann::json::parse(stream, nullptr, false);
        if (!settings.is_object())
            return -1;

        const auto it = settings.find("ReShadeHandlingModeV2");
        if (it == settings.end())
            return automatic;
        if (!it->is_number_integer() || (*it != automatic && *it != present && *it != overlay))
            return -1;

        return it->get<int32_t>();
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

const char* reshade::registration_status(uint32_t value) noexcept {
    switch (value) {
        case registered: return "registered at the native entrypoint";
        case unavailable: return "no unique supported Full module";
        case no_selection: return "no eligible add-on selection";
        case unsafe_start: return "no exclusive native startup";
        default: return "registration failed";
    }
}

extern "C" uint32_t __cdecl BootReShadeRegisterAtEntryPoint(const char* configuration_path) noexcept try {
    if (attempted.test_and_set())
        return unsafe_start;
    if (!configuration_path)
        return refuse_unsafe_start();

    auto module = reshade::find_module();
    if (!module.handle)
        return unavailable;

    const auto mode = read_mode(configuration_path);
    if (mode < 0)
        return no_selection;

    // Freeze the exact listener set before exposing any callback. In particular,
    // merely subscribing to overlay keeps ReShade GUI work active.
    const std::array<uint32_t, 7> events{6, 8, 9, 10, 72, 74, mode == overlay ? 81u : 75u};
    const size_t count = mode == present ? 6 : 7;
    std::array<void*, events.size()> entries{};
    for (size_t i = 0; i < count; ++i) {
        entries[i] = reshade::event_entry(events[i]);
        if (!entries[i] || !utils::loaded_module(g_hModule).owns_address(entries[i]))
            return failed;
    }

    HMODULE retained;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(entries[0]), &retained))
        return failed;
    reshade::module_reference boot(retained, FreeLibrary);
    const auto ntdll = GetModuleHandleW(L"ntdll.dll");
    if (retained != g_hModule || !known_layout(ntdll))
        return refuse_unsafe_start();

    // All module discovery, hashing, configuration and callback preparation precede
    // this guard. The pinned registration calls support use during DLL initialization.
    const reshade::startup_window window(ntdll);
    if (!window || !only_loader_workers(ntdll))
        return refuse_unsafe_start();

    // No game code, message pump, thread creation, CLR or DXGI calls between the
    // owner check and completion. The qualified SDK calls run synchronously here.
    if (!module.register_addon(retained, module.api))
        return failed;

    // ReShade now owns this registration, even if a later callback cannot be published.
    const auto owner = boot.release();
    const auto image = module.handle.release();
    for (size_t i = 0; i < count; ++i)
        module.register_event(owner, events[i], entries[i]);

    registered_api = module.api;
    registered_mode = mode;
    completed.store(image, std::memory_order_release);
    return registered;
} catch (...) {
    return failed;
}

// No late mutation or retry. The managed side binds only to this complete registration.
extern "C" __declspec(dllexport) bool __cdecl BootReShadeHasRegistration(HMODULE module, uint32_t api, int32_t mode) noexcept {
    return module && completed.load(std::memory_order_acquire) == module && registered_api == api && registered_mode == mode;
}

// Only the first attempt can establish why an exclusive window was unavailable.
extern "C" __declspec(dllexport) bool __cdecl BootReShadeWasStartupUnsafe() noexcept {
    return unsafe_startup.load();
}
