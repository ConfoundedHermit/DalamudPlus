#pragma once

#include <Windows.h>

namespace reshade {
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
