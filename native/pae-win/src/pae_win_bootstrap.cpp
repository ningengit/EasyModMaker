#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#ifndef NETHOST_USE_AS_STATIC
#define NETHOST_USE_AS_STATIC
#endif
#include <coreclr_delegates.h>
#include <hostfxr.h>
#include <nethost.h>

#include <MinHook.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstdint>
#include <iterator>
#include <mutex>
#include <string>

#include "pae_win_bridge.h"

namespace {

HMODULE g_proxyModule = nullptr;
std::atomic<bool> g_il2cppHooked{false};
std::once_flag g_bootOnce;
std::mutex g_logMutex;
std::mutex g_hookMutex;
std::string g_paeDirUtf8;
std::string g_logPathUtf8;

typedef int (*Il2CppInitFn)(const char* domain_name);
Il2CppInitFn g_origIl2CppInit = nullptr;

typedef HMODULE(WINAPI* LoadLibraryWFn)(LPCWSTR);
typedef HMODULE(WINAPI* LoadLibraryExWFn)(LPCWSTR, HANDLE, DWORD);
typedef HMODULE(WINAPI* LoadLibraryAFn)(LPCSTR);
typedef HMODULE(WINAPI* LoadLibraryExAFn)(LPCSTR, HANDLE, DWORD);

LoadLibraryWFn g_origLoadLibraryW = nullptr;
LoadLibraryExWFn g_origLoadLibraryExW = nullptr;
LoadLibraryAFn g_origLoadLibraryA = nullptr;
LoadLibraryExAFn g_origLoadLibraryExA = nullptr;

void pae_win_log(int32_t priority, const char* message) {
    if (!message) return;
    const char* level = (priority >= 6) ? "ERROR" : (priority == 5 ? "WARN" : "INFO");

    std::lock_guard<std::mutex> lock(g_logMutex);
    OutputDebugStringA(message);
    OutputDebugStringA("\n");

    if (!g_logPathUtf8.empty()) {
        int wlen = MultiByteToWideChar(CP_UTF8, 0, g_logPathUtf8.c_str(), -1, nullptr, 0);
        if (wlen > 0) {
            std::wstring wpath(static_cast<size_t>(wlen), L'\0');
            MultiByteToWideChar(CP_UTF8, 0, g_logPathUtf8.c_str(), -1, wpath.data(), wlen);
            FILE* f = nullptr;
            if (_wfopen_s(&f, wpath.c_str(), L"ab") == 0 && f) {
                std::fprintf(f, "[%s] %s\n", level, message);
                std::fclose(f);
            }
        }
    }
}

void pae_logf(int32_t priority, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    buf[sizeof(buf) - 1] = '\0';
    pae_win_log(priority, buf);
}

std::string wide_to_utf8(const std::wstring& ws) {
    if (ws.empty()) return {};
    int needed = WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), nullptr, 0, nullptr, nullptr);
    if (needed <= 0) return {};
    std::string out(static_cast<size_t>(needed), '\0');
    WideCharToMultiByte(CP_UTF8, 0, ws.c_str(), static_cast<int>(ws.size()), out.data(), needed, nullptr, nullptr);
    return out;
}

std::wstring get_pae_dir_w() {
    wchar_t buf[MAX_PATH * 2]{};
    DWORD n = GetModuleFileNameW(g_proxyModule, buf, static_cast<DWORD>(std::size(buf)));
    if (n == 0) return L"";
    std::wstring path(buf, n);
    size_t slash = path.find_last_of(L"\\/");
    if (slash == std::wstring::npos) return L"";
    return path.substr(0, slash) + L"\\pae";
}

bool ends_with_ci(const wchar_t* s, const wchar_t* suffix) {
    if (!s || !suffix) return false;
    size_t slen = wcslen(s);
    size_t suflen = wcslen(suffix);
    if (slen < suflen) return false;
    return _wcsicmp(s + (slen - suflen), suffix) == 0;
}

bool ends_with_ci_a(const char* s, const char* suffix) {
    if (!s || !suffix) return false;
    size_t slen = strlen(s);
    size_t suflen = strlen(suffix);
    if (slen < suflen) return false;
    return _stricmp(s + (slen - suflen), suffix) == 0;
}

void* pae_win_hook_addr(void* target_addr, void* new_addr, void** orig_addr, int32_t* out_errno) {
    if (out_errno) *out_errno = 0;
    if (!target_addr || !new_addr || !orig_addr) {
        if (out_errno) *out_errno = -1;
        return nullptr;
    }

    std::lock_guard<std::mutex> lock(g_hookMutex);
    MH_STATUS s = MH_CreateHook(target_addr, new_addr, orig_addr);
    if (s == MH_OK) {
        s = MH_EnableHook(target_addr);
    }
    if (s != MH_OK) {
        if (out_errno) *out_errno = static_cast<int32_t>(s);
        pae_logf(6, "[PAE] MH_CreateHook/EnableHook(%p) failed: status=%d (%s)", target_addr, static_cast<int>(s), MH_StatusToString(s));
        return nullptr;
    }
    return target_addr;
}

int32_t pae_win_unhook(void* stub) {
    if (!stub) return -1;
    std::lock_guard<std::mutex> lock(g_hookMutex);
    MH_DisableHook(stub);
    return static_cast<int32_t>(MH_RemoveHook(stub));
}

bool file_exists_w(const std::wstring& path) {
    DWORD attrs = GetFileAttributesW(path.c_str());
    return attrs != INVALID_FILE_ATTRIBUTES && (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
}

void bootstrap_coreclr_for_game(HMODULE hGameAssembly) {
    std::wstring paeDirW = get_pae_dir_w();
    if (paeDirW.empty()) return;

    g_paeDirUtf8 = wide_to_utf8(paeDirW);
    g_logPathUtf8 = g_paeDirUtf8 + "\\pae_native.log";

    std::wstring runtimeDll = paeDirW + L"\\PlainAndEasyInjector.Il2Cpp.Runtime.dll";
    std::wstring runtimeCfg = paeDirW + L"\\PlainAndEasyInjector.Il2Cpp.Runtime.runtimeconfig.json";
    if (!file_exists_w(runtimeDll) || !file_exists_w(runtimeCfg)) {
        pae_logf(5, "[PAE] Missing runtime DLL or runtimeconfig.json under %s; skipping CoreCLR boot.", g_paeDirUtf8.c_str());
        return;
    }

    pae_logf(4, "[PAE] Booting CoreCLR from '%s' (GameAssembly=%p)", g_paeDirUtf8.c_str(), hGameAssembly);

    wchar_t hostfxrPath[MAX_PATH * 2]{};
    size_t bufLen = std::size(hostfxrPath);
    get_hostfxr_parameters params{};
    params.size = sizeof(params);
    params.assembly_path = runtimeDll.c_str();
    int rc = get_hostfxr_path(hostfxrPath, &bufLen, &params);
    if (rc != 0) {
        std::wstring localHostfxr = paeDirW + L"\\hostfxr.dll";
        if (file_exists_w(localHostfxr)) {
            wcsncpy_s(hostfxrPath, localHostfxr.c_str(), _TRUNCATE);
            rc = 0;
        } else {
            pae_logf(6, "[PAE] get_hostfxr_path failed: 0x%08x", static_cast<unsigned>(rc));
            return;
        }
    }

    HMODULE hHostfxr = LoadLibraryW(hostfxrPath);
    if (!hHostfxr) {
        pae_logf(6, "[PAE] LoadLibraryW(hostfxr) failed: err=%lu", GetLastError());
        return;
    }

    auto initForConfig = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn>(
        GetProcAddress(hHostfxr, "hostfxr_initialize_for_runtime_config"));
    auto getDelegate = reinterpret_cast<hostfxr_get_runtime_delegate_fn>(
        GetProcAddress(hHostfxr, "hostfxr_get_runtime_delegate"));
    auto closeCtx = reinterpret_cast<hostfxr_close_fn>(
        GetProcAddress(hHostfxr, "hostfxr_close"));

    if (!initForConfig || !getDelegate || !closeCtx) {
        pae_logf(6, "[PAE] hostfxr missing required exports.");
        return;
    }

    hostfxr_handle hostCtx = nullptr;
    int32_t hrc = initForConfig(runtimeCfg.c_str(), nullptr, &hostCtx);
    if (hrc != 0 && hrc != 1 && hrc != 2) {
        pae_logf(6, "[PAE] hostfxr_initialize_for_runtime_config failed: 0x%08x", static_cast<unsigned>(hrc));
        return;
    }

    load_assembly_and_get_function_pointer_fn loadAndGetFn = nullptr;
    hrc = getDelegate(hostCtx, hdt_load_assembly_and_get_function_pointer, reinterpret_cast<void**>(&loadAndGetFn));
    if (hrc != 0 || !loadAndGetFn) {
        pae_logf(6, "[PAE] hostfxr_get_runtime_delegate failed: 0x%08x", static_cast<unsigned>(hrc));
        closeCtx(hostCtx);
        return;
    }

    typedef int(CORECLR_DELEGATE_CALLTYPE* InitializeNativeFn)(void* ctx);
    InitializeNativeFn initNative = nullptr;
    hrc = loadAndGetFn(
        runtimeDll.c_str(),
        L"PlainAndEasyInjector.Il2Cpp.Runtime.PaeIl2CppBootstrap, PlainAndEasyInjector.Il2Cpp.Runtime",
        L"InitializeNative",
        UNMANAGEDCALLERSONLY_METHOD,
        nullptr,
        reinterpret_cast<void**>(&initNative));

    if (hrc != 0 || !initNative) {
        pae_logf(6, "[PAE] load_assembly_and_get_function_pointer failed: 0x%08x", static_cast<unsigned>(hrc));
        closeCtx(hostCtx);
        return;
    }

    PaeNativeBridgeContext ctx{};
    ctx.struct_size = sizeof(PaeNativeBridgeContext);
    ctx.libil2cpp_handle = hGameAssembly;
    ctx.libil2cpp_base = hGameAssembly;
    ctx.pae_dir = g_paeDirUtf8.c_str();
    ctx.hook_func_addr = pae_win_hook_addr;
    ctx.unhook_func = pae_win_unhook;
    ctx.log_fn = pae_win_log;

    int res = initNative(&ctx);
    pae_logf(4, "[PAE] PaeIl2CppBootstrap.InitializeNative returned %d", res);
    closeCtx(hostCtx);
}

int detour_il2cpp_init(const char* domain_name) {
    int rc = g_origIl2CppInit ? g_origIl2CppInit(domain_name) : 0;
    HMODULE hGame = GetModuleHandleW(L"GameAssembly.dll");
    std::call_once(g_bootOnce, [hGame]() {
        if (hGame) {
            bootstrap_coreclr_for_game(hGame);
        }
    });
    return rc;
}

void hook_il2cpp_init_if_needed(HMODULE hGameAssembly) {
    if (!hGameAssembly) return;
    bool expected = false;
    if (!g_il2cppHooked.compare_exchange_strong(expected, true)) {
        return;
    }

    void* initAddr = reinterpret_cast<void*>(GetProcAddress(hGameAssembly, "il2cpp_init"));
    if (!initAddr) {
        g_il2cppHooked.store(false);
        return;
    }

    std::lock_guard<std::mutex> lock(g_hookMutex);
    MH_STATUS s = MH_Initialize();
    if (s != MH_OK && s != MH_ERROR_ALREADY_INITIALIZED) {
        return;
    }
    if (MH_CreateHook(initAddr, reinterpret_cast<void*>(&detour_il2cpp_init), reinterpret_cast<void**>(&g_origIl2CppInit)) == MH_OK) {
        MH_EnableHook(initAddr);
    }
}

void patch_module_iat(HMODULE mod);

HMODULE WINAPI hook_LoadLibraryW(LPCWSTR lpLibFileName) {
    HMODULE mod = g_origLoadLibraryW ? g_origLoadLibraryW(lpLibFileName) : LoadLibraryW(lpLibFileName);
    if (mod) {
        if (ends_with_ci(lpLibFileName, L"GameAssembly.dll")) {
            hook_il2cpp_init_if_needed(mod);
        } else if (ends_with_ci(lpLibFileName, L"UnityPlayer.dll")) {
            patch_module_iat(mod);
        }
    }
    return mod;
}

HMODULE WINAPI hook_LoadLibraryExW(LPCWSTR lpLibFileName, HANDLE hFile, DWORD dwFlags) {
    HMODULE mod = g_origLoadLibraryExW ? g_origLoadLibraryExW(lpLibFileName, hFile, dwFlags) : LoadLibraryExW(lpLibFileName, hFile, dwFlags);
    if (mod && (dwFlags & (LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_DATAFILE_EXCLUSIVE | LOAD_LIBRARY_AS_IMAGE_RESOURCE)) == 0) {
        if (ends_with_ci(lpLibFileName, L"GameAssembly.dll")) {
            hook_il2cpp_init_if_needed(mod);
        } else if (ends_with_ci(lpLibFileName, L"UnityPlayer.dll")) {
            patch_module_iat(mod);
        }
    }
    return mod;
}

HMODULE WINAPI hook_LoadLibraryA(LPCSTR lpLibFileName) {
    HMODULE mod = g_origLoadLibraryA ? g_origLoadLibraryA(lpLibFileName) : LoadLibraryA(lpLibFileName);
    if (mod) {
        if (ends_with_ci_a(lpLibFileName, "GameAssembly.dll")) {
            hook_il2cpp_init_if_needed(mod);
        } else if (ends_with_ci_a(lpLibFileName, "UnityPlayer.dll")) {
            patch_module_iat(mod);
        }
    }
    return mod;
}

HMODULE WINAPI hook_LoadLibraryExA(LPCSTR lpLibFileName, HANDLE hFile, DWORD dwFlags) {
    HMODULE mod = g_origLoadLibraryExA ? g_origLoadLibraryExA(lpLibFileName, hFile, dwFlags) : LoadLibraryExA(lpLibFileName, hFile, dwFlags);
    if (mod && (dwFlags & (LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_DATAFILE_EXCLUSIVE | LOAD_LIBRARY_AS_IMAGE_RESOURCE)) == 0) {
        if (ends_with_ci_a(lpLibFileName, "GameAssembly.dll")) {
            hook_il2cpp_init_if_needed(mod);
        } else if (ends_with_ci_a(lpLibFileName, "UnityPlayer.dll")) {
            patch_module_iat(mod);
        }
    }
    return mod;
}

bool ascii_iequals(const char* a, const char* b) {
    while (*a && *b) {
        char ca = (*a >= 'A' && *a <= 'Z') ? (*a + 32) : *a;
        char cb = (*b >= 'A' && *b <= 'Z') ? (*b + 32) : *b;
        if (ca != cb) return false;
        ++a;
        ++b;
    }
    return *a == 0 && *b == 0;
}

void patch_iat_slot(IMAGE_THUNK_DATA* thunk, void* replacement, void** outOrig) {
    ULONG_PTR current = thunk->u1.Function;
    if (!current || reinterpret_cast<void*>(current) == replacement) return;
    if (*outOrig == nullptr) {
        *outOrig = reinterpret_cast<void*>(current);
    }
    DWORD oldProt = 0;
    if (VirtualProtect(&thunk->u1.Function, sizeof(ULONG_PTR), PAGE_READWRITE, &oldProt)) {
        thunk->u1.Function = reinterpret_cast<ULONG_PTR>(replacement);
        VirtualProtect(&thunk->u1.Function, sizeof(ULONG_PTR), oldProt, &oldProt);
    }
}

void patch_module_iat(HMODULE mod) {
    if (!mod) return;
    auto base = reinterpret_cast<const uint8_t*>(mod);
    auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    auto nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;

    const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (dir.VirtualAddress == 0 || dir.Size == 0) return;

    auto imp = reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress);
    for (; imp->Name != 0; ++imp) {
        const char* dllName = reinterpret_cast<const char*>(base + imp->Name);
        if (!ascii_iequals(dllName, "KERNEL32.dll")) continue;

        auto origThunk = reinterpret_cast<const IMAGE_THUNK_DATA*>(base + (imp->OriginalFirstThunk ? imp->OriginalFirstThunk : imp->FirstThunk));
        auto iatThunk = reinterpret_cast<IMAGE_THUNK_DATA*>(const_cast<uint8_t*>(base) + imp->FirstThunk);

        for (; origThunk->u1.AddressOfData != 0; ++origThunk, ++iatThunk) {
            if (IMAGE_SNAP_BY_ORDINAL(origThunk->u1.Ordinal)) continue;
            auto ibn = reinterpret_cast<const IMAGE_IMPORT_BY_NAME*>(base + origThunk->u1.AddressOfData);
            const char* fnName = reinterpret_cast<const char*>(ibn->Name);

            if (strcmp(fnName, "LoadLibraryW") == 0) {
                patch_iat_slot(iatThunk, reinterpret_cast<void*>(&hook_LoadLibraryW), reinterpret_cast<void**>(&g_origLoadLibraryW));
            } else if (strcmp(fnName, "LoadLibraryExW") == 0) {
                patch_iat_slot(iatThunk, reinterpret_cast<void*>(&hook_LoadLibraryExW), reinterpret_cast<void**>(&g_origLoadLibraryExW));
            } else if (strcmp(fnName, "LoadLibraryA") == 0) {
                patch_iat_slot(iatThunk, reinterpret_cast<void*>(&hook_LoadLibraryA), reinterpret_cast<void**>(&g_origLoadLibraryA));
            } else if (strcmp(fnName, "LoadLibraryExA") == 0) {
                patch_iat_slot(iatThunk, reinterpret_cast<void*>(&hook_LoadLibraryExA), reinterpret_cast<void**>(&g_origLoadLibraryExA));
            }
        }
    }
}

} // namespace

extern "C" void pae_win_on_process_attach(void* proxy_module) {
    g_proxyModule = static_cast<HMODULE>(proxy_module);
    patch_module_iat(GetModuleHandleW(nullptr));
    patch_module_iat(GetModuleHandleW(L"UnityPlayer.dll"));
}
