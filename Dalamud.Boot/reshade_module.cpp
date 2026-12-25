#include "reshade_module.h"

#include <new>
#include <span>
#include <Psapi.h>

#include "utils.h"

namespace {
    bool is_initialized_image(HMODULE image) {
        // DONT_RESOLVE_DLL_REFERENCES mappings expose the same image and exports,
        // but the loader has no entry point for them. Never call an unresolved image.
        MODULEINFO loaded;
        IMAGE_DOS_HEADER dos;
        IMAGE_NT_HEADERS64 nt;
        return GetModuleInformation(GetCurrentProcess(), image, &loaded, sizeof(loaded)) &&
            loaded.lpBaseOfDll == image && loaded.EntryPoint &&
            ReadProcessMemory(GetCurrentProcess(), image, &dos, sizeof(dos), nullptr) &&
            dos.e_magic == IMAGE_DOS_SIGNATURE && dos.e_lfanew > 0 &&
            ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const BYTE*>(image) + dos.e_lfanew, &nt, sizeof(nt), nullptr) &&
            nt.Signature == IMAGE_NT_SIGNATURE && nt.FileHeader.Machine == IMAGE_FILE_MACHINE_AMD64 &&
            nt.OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC &&
            // The signed, limited edition exports the same API but cannot register event 72.
            // Exclude certificate-bearing images. Actual delivery still has to qualify at runtime.
            nt.OptionalHeader.NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_SECURITY &&
            !nt.OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_SECURITY].Size &&
            nt.OptionalHeader.AddressOfEntryPoint != 0 && nt.OptionalHeader.AddressOfEntryPoint < loaded.SizeOfImage &&
            loaded.EntryPoint == reinterpret_cast<const BYTE*>(image) + nt.OptionalHeader.AddressOfEntryPoint;
    }

    bool is_entry(HMODULE image, const void* address) {
        MEMORY_BASIC_INFORMATION page;
        return address && VirtualQuery(address, &page, sizeof(page)) == sizeof(page) &&
            page.AllocationBase == image && page.Type == MEM_IMAGE && page.State == MEM_COMMIT &&
            (page.Protect == PAGE_EXECUTE || page.Protect == PAGE_EXECUTE_READ ||
             page.Protect == PAGE_EXECUTE_READWRITE || page.Protect == PAGE_EXECUTE_WRITECOPY);
    }

    reshade::module_reference unique_module() noexcept {
        HMODULE local[256];
        HMODULE* images = local;
        DWORD needed;
        if (!EnumProcessModules(GetCurrentProcess(), local, sizeof(local), &needed))
            return {nullptr, FreeLibrary};

        std::unique_ptr<HMODULE[]> overflow;
        if (needed > sizeof(local)) {
            const auto capacity = needed;
            overflow.reset(new (std::nothrow) HMODULE[capacity / sizeof(HMODULE)]);
            images = overflow.get();
            if (!images || !EnumProcessModules(GetCurrentProcess(), images, capacity, &needed) || needed > capacity)
                return {nullptr, FreeLibrary};
        }

        reshade::module_reference selected(nullptr, FreeLibrary);
        for (const auto image : std::span(images, needed / sizeof(HMODULE))) {
            HMODULE retained;
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS, reinterpret_cast<LPCWSTR>(image), &retained))
                return {nullptr, FreeLibrary};

            reshade::module_reference owner(retained, FreeLibrary);
            if (retained != image)
                return {nullptr, FreeLibrary};

            const auto register_addon = GetProcAddress(image, "ReShadeRegisterAddon");
            const auto register_event = GetProcAddress(image, "ReShadeRegisterEventForAddon");
            if (!register_addon && !register_event && !GetProcAddress(image, "ReShadeVersion"))
                continue;

            // A partial second candidate also makes the dispatcher ambiguous.
            if (selected || !register_addon || !register_event)
                return {nullptr, FreeLibrary};

            selected = std::move(owner);
        }
        return selected;
    }
}

bool reshade::matches_proxy(HMODULE image, const void* proxy, const void* present, const void* resize) noexcept {
    // The managed inspection holds the actual ReShade proxy while binding. Recheck its
    // live IDXGISwapChain slots in case another overlay changed them during discovery.
    const void* table = nullptr;
    const void* slots[14]{};
    return proxy && present != resize && unique_module().get() == image &&
        ReadProcessMemory(GetCurrentProcess(), proxy, &table, sizeof(table), nullptr) && table &&
        ReadProcessMemory(GetCurrentProcess(), table, slots, sizeof(slots), nullptr) &&
        slots[8] == present && slots[13] == resize && is_entry(image, present) && is_entry(image, resize);
}

reshade::verified_module reshade::find_module() try {
    auto selected = unique_module();
    if (!selected || !is_initialized_image(selected.get()))
        return {};

    const auto addon = GetProcAddress(selected.get(), "ReShadeRegisterAddon");
    const auto event = GetProcAddress(selected.get(), "ReShadeRegisterEventForAddon");
    const auto version = GetProcAddress(selected.get(), "ReShadeVersion");
    if (!version || !utils::loaded_module(selected.get()).owns_address(reinterpret_cast<const void*>(version)) ||
        addon == event || !is_entry(selected.get(), reinterpret_cast<const void*>(addon)) ||
        !is_entry(selected.get(), reinterpret_cast<const void*>(event)))
        return {};

    return {std::move(selected), reinterpret_cast<decltype(verified_module::register_addon)>(addon),
            reinterpret_cast<decltype(verified_module::register_event)>(event)};
} catch (...) {
    return {};
}
