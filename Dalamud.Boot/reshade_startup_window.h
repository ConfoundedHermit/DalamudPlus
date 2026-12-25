#pragma once

#include <Windows.h>
#include <processsnapshot.h>

namespace reshade {
    // Snapshot support is optional. Resolve every operation, including cleanup,
    // before taking the loader lock so a missing export only disables registration.
    struct snapshot_api {
        decltype(&PssCaptureSnapshot) capture;
        decltype(&PssFreeSnapshot) release;
        decltype(&PssWalkMarkerCreate) create_marker;
        decltype(&PssWalkMarkerFree) free_marker;
        decltype(&PssWalkSnapshot) walk;

        explicit snapshot_api(HMODULE kernel) noexcept
            : capture(reinterpret_cast<decltype(capture)>(GetProcAddress(kernel, "PssCaptureSnapshot"))),
              release(reinterpret_cast<decltype(release)>(GetProcAddress(kernel, "PssFreeSnapshot"))),
              create_marker(reinterpret_cast<decltype(create_marker)>(GetProcAddress(kernel, "PssWalkMarkerCreate"))),
              free_marker(reinterpret_cast<decltype(free_marker)>(GetProcAddress(kernel, "PssWalkMarkerFree"))),
              walk(reinterpret_cast<decltype(walk)>(GetProcAddress(kernel, "PssWalkSnapshot"))) {}

        explicit operator bool() const noexcept { return capture && release && create_marker && free_marker && walk; }
    };

    // A snapshot can exclude existing application threads only. Serialize normal
    // thread initialization from before that snapshot through the final SDK call.
    // Never wait for another loader operation or run managed code under this guard.
    class startup_window {
        using lock_fn = LONG(NTAPI*)(ULONG, ULONG*, void**);
        using unlock_fn = LONG(NTAPI*)(ULONG, void*);

        unlock_fn unlock = nullptr;
        void* cookie = nullptr;

    public:
        explicit startup_window(HMODULE ntdll) noexcept {
            const auto lock = reinterpret_cast<lock_fn>(GetProcAddress(ntdll, "LdrLockLoaderLock"));
            unlock = reinterpret_cast<unlock_fn>(GetProcAddress(ntdll, "LdrUnlockLoaderLock"));
            constexpr ULONG try_only = 2, acquired = 1;
            ULONG disposition = 0;
            void* token = nullptr;
            if (lock && unlock && lock(try_only, &disposition, &token) == 0 && disposition == acquired)
                cookie = token;
        }

        startup_window(const startup_window&) = delete;
        startup_window& operator=(const startup_window&) = delete;

        ~startup_window() {
            if (cookie)
                unlock(0, cookie);
        }

        explicit operator bool() const noexcept { return cookie != nullptr; }
    };
}
