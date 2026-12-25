#include "reshade_module.h"

#include <format>
#include <memory>
#include <span>

#include <bcrypt.h>
#include <Psapi.h>

#include "utils.h"

namespace {
    // Official Full x64 releases only. Each row also pins the proxy's Present and ResizeBuffers.
    constexpr reshade::build builds[] = {
        {5487616, "EC9245D05C11751F2AC0D2256E6921AD8FB36BE9172EF6D587856591EB729A25", 18, 0x3c9d0, 0x3d790, 0x16c860, 0x16cc80},
        {5592064, "0CEE63F9C9F13F3AC909C5B4903F4DBB4B719A7AB3B4F13B0DEAF83C814B94F7", 20, 0x3fe90, 0x40cb0, 0x17f910, 0x17ffc0},
        {5761536, "3077D9683D2A567DC86C2D936D817B6E9CB7BDD31F060EB8223F6ABD6ADDC75B", 21, 0x3fbe0, 0x40ac0, 0x171fb0, 0x1723d0},
        {5757440, "DF86E94E6ED75C8CC19866A33064CA6467E6122F8BCDB595F8D234241540852B", 21, 0x3fbd0, 0x40ab0, 0x172350, 0x172770},
    };

    const reshade::build* identify(HMODULE image) {
        const auto path = utils::loaded_module(image).path();
        if (!path)
            return nullptr;

        const auto handle = CreateFileW(path->c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
        if (handle == INVALID_HANDLE_VALUE)
            return nullptr;

        const std::unique_ptr<void, decltype(&CloseHandle)> file(handle, CloseHandle);
        LARGE_INTEGER size;
        if (!GetFileSizeEx(handle, &size))
            return nullptr;

        for (const auto& candidate : builds) {
            if (candidate.size != size.QuadPart)
                continue;

            const auto bytes = std::make_unique_for_overwrite<UCHAR[]>(candidate.size);
            DWORD read;
            UCHAR digest[32];
            if (!ReadFile(handle, bytes.get(), candidate.size, &read, nullptr) || read != candidate.size ||
                BCryptHash(BCRYPT_SHA256_ALG_HANDLE, nullptr, 0, bytes.get(), read, digest, sizeof(digest)) < 0)
                return nullptr;

            std::string hex;
            for (const auto b : digest)
                std::format_to(std::back_inserter(hex), "{:02X}", b);
            return hex == candidate.sha256 ? &candidate : nullptr;
        }
        return nullptr;
    }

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
            nt.OptionalHeader.AddressOfEntryPoint != 0 && nt.OptionalHeader.AddressOfEntryPoint < loaded.SizeOfImage &&
            loaded.EntryPoint == reinterpret_cast<const BYTE*>(image) + nt.OptionalHeader.AddressOfEntryPoint;
    }

    bool is_entry(HMODULE image, FARPROC address, DWORD rva) {
        MEMORY_BASIC_INFORMATION page;
        return reinterpret_cast<uintptr_t>(address) == reinterpret_cast<uintptr_t>(image) + rva &&
            VirtualQuery(reinterpret_cast<const void*>(address), &page, sizeof(page)) == sizeof(page) &&
            page.AllocationBase == image && page.Type == MEM_IMAGE && page.State == MEM_COMMIT &&
            (page.Protect == PAGE_EXECUTE || page.Protect == PAGE_EXECUTE_READ ||
             page.Protect == PAGE_EXECUTE_READWRITE || page.Protect == PAGE_EXECUTE_WRITECOPY);
    }

    reshade::module_reference unique_module() noexcept {
        HMODULE images[1024];
        DWORD needed;
        if (!EnumProcessModules(GetCurrentProcess(), images, sizeof(images), &needed) || needed > sizeof(images))
            return {nullptr, FreeLibrary};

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

bool reshade::build::matches_proxy(HMODULE image, void* present, void* resize) const noexcept {
    // The verified image is retained for the process lifetime. A second dispatcher
    // could have loaded between registration and managed swap chain discovery.
    return unique_module().get() == image &&
        is_entry(image, reinterpret_cast<FARPROC>(present), present_rva) &&
        is_entry(image, reinterpret_cast<FARPROC>(resize), resize_rva);
}

reshade::verified_module reshade::find_module() try {
    auto selected = unique_module();
    if (!selected || !is_initialized_image(selected.get()))
        return {};

    const auto addon = GetProcAddress(selected.get(), "ReShadeRegisterAddon");
    const auto event = GetProcAddress(selected.get(), "ReShadeRegisterEventForAddon");
    const auto binding = identify(selected.get());
    if (!binding || !is_entry(selected.get(), addon, binding->addon_rva) || !is_entry(selected.get(), event, binding->event_rva))
        return {};

    return {std::move(selected), binding, reinterpret_cast<decltype(verified_module::register_addon)>(addon),
            reinterpret_cast<decltype(verified_module::register_event)>(event)};
} catch (...) {
    return {};
}
