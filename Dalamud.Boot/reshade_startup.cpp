#include "reshade_startup.h"

#include <atomic>
#include <filesystem>
#include <fstream>

#include <Windows.h>
#include <Psapi.h>
#include <nlohmann/json.hpp>

#include "globals.h"
#include "reshade_module.h"
#include "reshade_startup_window.h"
#include "utils.h"

namespace {
    std::atomic_flag attempted{};
    std::atomic<HMODULE> completed{};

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
        // Only these x64 layouts permit reading the private SameTebFlags field.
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

    bool has_thread_flags(void* teb, USHORT expected) {
        constexpr size_t same_teb_flags = 0x17ee;
        USHORT flags;
        return teb && ReadProcessMemory(GetCurrentProcess(), static_cast<BYTE*>(teb) + same_teb_flags,
                                        &flags, sizeof(flags), nullptr) && flags == expected;
    }

    bool exclusive_startup(const reshade::snapshot_api& api, HMODULE ntdll, bool known, const void* entry) {
        HPSS snapshot;
        if (api.capture(GetCurrentProcess(), PSS_CAPTURE_THREADS, 0, &snapshot) != ERROR_SUCCESS)
            return false;

        constexpr USHORT initial_thread = 0x400, ran_process_init = 0x20, loader_worker = 0x2000;
        PSS_THREAD_ENTRY primary{};
        bool workers = false;
        HPSSWALK marker;
        DWORD status = api.create_marker(nullptr, &marker);
        if (status == ERROR_SUCCESS) {
            PSS_THREAD_ENTRY thread{};
            while ((status = api.walk(snapshot, PSS_WALK_THREADS, marker, &thread, sizeof(thread))) == ERROR_SUCCESS) {
                if (thread.ProcessId != GetCurrentProcessId() || thread.Flags != PSS_THREAD_FLAGS_NONE)
                    break;

                if (thread.ThreadId == GetCurrentThreadId()) {
                    if (primary.ThreadId)
                        break;
                    primary = thread;
                    continue;
                }

                // An ntdll start address alone cannot distinguish a loader worker from a pool thread.
                if (!known || !has_thread_flags(thread.TebBaseAddress, loader_worker) ||
                    !utils::loaded_module(ntdll).owns_address(thread.Win32StartAddress))
                    break;

                workers = true;
            }
            api.free_marker(marker);
        }
        api.release(GetCurrentProcess(), snapshot);
        if (!primary.ThreadId || status != ERROR_NO_MORE_ITEMS)
            return false;

        // A complete snapshot of the executable's entry thread alone needs no private TEB layout.
        if (!workers && entry && primary.Win32StartAddress == entry)
            return true;

        return known && has_thread_flags(primary.TebBaseAddress, initial_thread | ran_process_init);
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
    const auto kernel = GetModuleHandleW(L"kernel32.dll");
    if (retained != g_hModule || !ntdll || !kernel || GetProcAddress(ntdll, "wine_get_version"))
        return unsafe_start;

    const snapshot_api api(kernel);
    if (!api)
        return unsafe_start;

    const bool known = known_layout(ntdll);
    MODULEINFO executable{};
    if (!GetModuleInformation(GetCurrentProcess(), g_hGameInstance, &executable, sizeof(executable)) ||
        executable.lpBaseOfDll != g_hGameInstance)
        executable.EntryPoint = nullptr;
    if (!known && !executable.EntryPoint)
        return unsafe_start;

    // Finish discovery, configuration and callback preparation before taking the loader lock.
    const startup_window window(ntdll);
    if (!window || !exclusive_startup(api, ntdll, known, executable.EntryPoint))
        return unsafe_start;

    // No game code, message pump, thread creation, CLR or DXGI calls between the
    // owner check and completion. The qualified SDK calls run synchronously here.
    // Request the SDK contract used by our seven callbacks. ReShade checks compatibility.
    constexpr uint32_t addon_api = 18;
    if (!module.register_addon(retained, addon_api))
        return "add-on registration failed";

    // ReShade now owns this registration, even if a later callback cannot be published.
    const auto owner = boot.release();
    const auto image = module.handle.release();
    for (const auto& listener : events)
        module.register_event(owner, listener.id, listener.entry);

    completed.store(image, std::memory_order_release);
    return "registered inert callbacks at the native entrypoint";
} catch (...) {
    return "registration failed";
}

// The managed side verifies swap chain order after NvPresent loads. This only arms
// our entry points and never changes ReShade's live listener registry.
extern "C" __declspec(dllexport) int __cdecl BootReShadeBindLateV2(
    HMODULE module, const void* proxy, const void* present, const void* resize, void* const* callbacks) noexcept {
    return module && completed.load(std::memory_order_acquire) == module &&
        reshade::matches_proxy(module, proxy, present, resize) && reshade::bind_callbacks(callbacks);
}
