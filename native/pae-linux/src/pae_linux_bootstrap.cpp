#ifndef _GNU_SOURCE
#define _GNU_SOURCE
#endif

#include <dlfcn.h>
#include <link.h>
#include <limits.h>
#include <sys/stat.h>
#include <unistd.h>

#ifndef NETHOST_USE_AS_STATIC
#define NETHOST_USE_AS_STATIC
#endif
#include <coreclr_delegates.h>
#include <hostfxr.h>
#include <nethost.h>

#include <safetyhook.hpp>

#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "pae_linux_bridge.h"

namespace {

std::atomic<bool> g_il2cppHooked{false};
std::once_flag g_bootOnce;
std::mutex g_logMutex;
std::mutex g_hookMutex;
std::string g_paeDir;
std::string g_logPath;
void* g_gameAsmHandle = nullptr;
safetyhook::InlineHook g_il2cppInitHook{};

void ensure_pae_paths();

void pae_linux_log(int32_t priority, const char* message) {
    if (!message) return;
    ensure_pae_paths();
    const char* level = (priority >= 6) ? "ERROR" : (priority == 5 ? "WARN" : "INFO");

    std::lock_guard<std::mutex> lock(g_logMutex);
    if (priority >= 5) {
        std::fprintf(stderr, "[PAE][%s] %s\n", level, message);
    }
    if (!g_logPath.empty()) {
        FILE* f = std::fopen(g_logPath.c_str(), "ab");
        if (f) {
            std::fprintf(f, "[%s] %s\n", level, message);
            std::fclose(f);
        }
    }
}

void pae_logf(int32_t priority, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    buf[sizeof(buf) - 1] = '\0';
    pae_linux_log(priority, buf);
}

bool file_exists(const std::string& path) {
    struct stat st{};
    return ::stat(path.c_str(), &st) == 0 && S_ISREG(st.st_mode);
}

bool ends_with_ci(const char* s, const char* suffix) {
    if (!s || !suffix) return false;
    size_t slen = std::strlen(s);
    size_t suflen = std::strlen(suffix);
    if (slen < suflen) return false;
    return ::strcasecmp(s + (slen - suflen), suffix) == 0;
}

std::string dirname_of(const std::string& path) {
    size_t pos = path.find_last_of('/');
    if (pos == std::string::npos) return ".";
    if (pos == 0) return "/";
    return path.substr(0, pos);
}

void ensure_pae_paths() {
    if (!g_paeDir.empty()) return;

    Dl_info info{};
    if (dladdr(reinterpret_cast<void*>(&ensure_pae_paths), &info) && info.dli_fname) {
        char resolved[PATH_MAX]{};
        const char* basePath = ::realpath(info.dli_fname, resolved) ? resolved : info.dli_fname;
        std::string soDir = dirname_of(basePath);
        std::string candidate = soDir + "/pae";
        if (file_exists(candidate + "/hooks.json") ||
            file_exists(candidate + "/PlainAndEasyInjector.Il2Cpp.Runtime.dll")) {
            g_paeDir = candidate;
        } else if (file_exists(soDir + "/hooks.json") ||
                   file_exists(soDir + "/PlainAndEasyInjector.Il2Cpp.Runtime.dll")) {
            g_paeDir = soDir;
        } else {
            g_paeDir = candidate;
        }
        g_logPath = g_paeDir + "/pae_native.log";
    }
}

void* pae_linux_hook_addr(void* target_addr, void* new_addr, void** orig_addr, int32_t* out_errno) {
    if (out_errno) *out_errno = 0;
    if (!target_addr || !new_addr || !orig_addr) {
        if (out_errno) *out_errno = -1;
        return nullptr;
    }

    std::lock_guard<std::mutex> lock(g_hookMutex);
    auto res = safetyhook::InlineHook::create(target_addr, new_addr);
    if (!res) {
        if (out_errno) *out_errno = static_cast<int32_t>(res.error().type);
        pae_logf(6, "[PAE] safetyhook::InlineHook::create(%p) failed: err=%d",
                 target_addr, static_cast<int>(res.error().type));
        return nullptr;
    }

    auto* box = new safetyhook::InlineHook(std::move(*res));
    *orig_addr = box->original<void*>();
    return box;
}

int32_t pae_linux_unhook(void* stub) {
    if (!stub) return -1;
    std::lock_guard<std::mutex> lock(g_hookMutex);
    delete reinterpret_cast<safetyhook::InlineHook*>(stub);
    return 0;
}

void bootstrap_coreclr_for_game(void* hGameAssembly, void* baseAddr) {
    ensure_pae_paths();
    if (g_paeDir.empty()) return;

    std::string runtimeDll = g_paeDir + "/PlainAndEasyInjector.Il2Cpp.Runtime.dll";
    std::string runtimeCfg = g_paeDir + "/PlainAndEasyInjector.Il2Cpp.Runtime.runtimeconfig.json";
    if (!file_exists(runtimeDll) || !file_exists(runtimeCfg)) {
        pae_logf(5, "[PAE] Missing runtime DLL or runtimeconfig.json under %s; skipping CoreCLR boot.", g_paeDir.c_str());
        return;
    }

    pae_logf(4, "[PAE] Booting CoreCLR from '%s' (GameAssembly=%p, base=%p)", g_paeDir.c_str(), hGameAssembly, baseAddr);

    char hostfxrPath[PATH_MAX]{};
    size_t bufLen = sizeof(hostfxrPath);
    get_hostfxr_parameters params{};
    params.size = sizeof(params);
    params.assembly_path = runtimeDll.c_str();
    int rc = get_hostfxr_path(hostfxrPath, &bufLen, &params);
    if (rc != 0) {
        std::string localHostfxr = g_paeDir + "/libhostfxr.so";
        if (file_exists(localHostfxr)) {
            std::snprintf(hostfxrPath, sizeof(hostfxrPath), "%s", localHostfxr.c_str());
            rc = 0;
        } else {
            pae_logf(6, "[PAE] get_hostfxr_path failed: 0x%08x", static_cast<unsigned>(rc));
            return;
        }
    }

    static auto real_dlopen = reinterpret_cast<void* (*)(const char*, int)>(dlsym(RTLD_NEXT, "dlopen"));
    void* hHostfxr = real_dlopen ? real_dlopen(hostfxrPath, RTLD_NOW | RTLD_LOCAL) : nullptr;
    if (!hHostfxr) {
        pae_logf(6, "[PAE] dlopen(libhostfxr.so) failed: %s", dlerror());
        return;
    }

    auto initForConfig = reinterpret_cast<hostfxr_initialize_for_runtime_config_fn>(
        dlsym(hHostfxr, "hostfxr_initialize_for_runtime_config"));
    auto getDelegate = reinterpret_cast<hostfxr_get_runtime_delegate_fn>(
        dlsym(hHostfxr, "hostfxr_get_runtime_delegate"));
    auto closeCtx = reinterpret_cast<hostfxr_close_fn>(
        dlsym(hHostfxr, "hostfxr_close"));

    if (!initForConfig || !getDelegate || !closeCtx) {
        pae_logf(6, "[PAE] libhostfxr.so missing required exports.");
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
        "PlainAndEasyInjector.Il2Cpp.Runtime.PaeIl2CppBootstrap, PlainAndEasyInjector.Il2Cpp.Runtime",
        "InitializeNative",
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
    ctx.libil2cpp_base = baseAddr;
    ctx.pae_dir = g_paeDir.c_str();
    ctx.hook_func_addr = pae_linux_hook_addr;
    ctx.unhook_func = pae_linux_unhook;
    ctx.log_fn = pae_linux_log;

    int res = initNative(&ctx);
    pae_logf(4, "[PAE] PaeIl2CppBootstrap.InitializeNative returned %d", res);
    closeCtx(hostCtx);
}

int detour_il2cpp_init(const char* domain_name) {
    int rc = g_il2cppInitHook.call<int>(domain_name);
    std::call_once(g_bootOnce, []() {
        void* initSym = g_gameAsmHandle ? dlsym(g_gameAsmHandle, "il2cpp_init") : dlsym(RTLD_DEFAULT, "il2cpp_init");
        Dl_info info{};
        void* base = (initSym && dladdr(initSym, &info)) ? info.dli_fbase : nullptr;
        if (g_gameAsmHandle && base) {
            bootstrap_coreclr_for_game(g_gameAsmHandle, base);
        } else {
            pae_logf(6, "[PAE] Could not resolve GameAssembly.so base address in detour_il2cpp_init.");
        }
    });
    return rc;
}

void try_hook_game_assembly(void* handle, const char* pathHint) {
    if (!handle || g_il2cppHooked.load()) return;

    void* initSym = dlsym(handle, "il2cpp_init");
    if (!initSym) return;

    if (g_il2cppHooked.exchange(true)) return;
    g_gameAsmHandle = handle;

    auto res = safetyhook::InlineHook::create(initSym, reinterpret_cast<void*>(&detour_il2cpp_init));
    if (res) {
        g_il2cppInitHook = std::move(*res);
        pae_logf(4, "[PAE] Hooked GameAssembly.so!il2cpp_init (%p) via %s",
                 initSym, pathHint ? pathHint : "<unknown>");
    } else {
        pae_logf(6, "[PAE] Failed to hook il2cpp_init (%p): err=%d",
                 initSym, static_cast<int>(res.error().type));
    }
}

int scan_loaded_phdr(struct dl_phdr_info* info, size_t, void*) {
    if (info && info->dlpi_name && ends_with_ci(info->dlpi_name, "GameAssembly.so")) {
        static auto real_dlopen = reinterpret_cast<void* (*)(const char*, int)>(dlsym(RTLD_NEXT, "dlopen"));
        if (real_dlopen) {
            void* handle = real_dlopen(info->dlpi_name, RTLD_NOW | RTLD_NOLOAD);
            if (handle) {
                try_hook_game_assembly(handle, info->dlpi_name);
            }
        }
        return 1;
    }
    return 0;
}

__attribute__((constructor)) void pae_linux_ctor() {
    ensure_pae_paths();
    dl_iterate_phdr(scan_loaded_phdr, nullptr);
}

} // namespace

extern "C" __attribute__((visibility("default")))
void* dlopen(const char* filename, int flags) {
    using DlopenFn = void* (*)(const char*, int);
    static DlopenFn real_dlopen = reinterpret_cast<DlopenFn>(dlsym(RTLD_NEXT, "dlopen"));
    thread_local bool in_hook = false;

    void* handle = real_dlopen ? real_dlopen(filename, flags) : nullptr;
    if (!in_hook && handle && filename && ends_with_ci(filename, "GameAssembly.so")) {
        in_hook = true;
        try_hook_game_assembly(handle, filename);
        in_hook = false;
    }
    return handle;
}
