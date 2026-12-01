#include "pae_bridge.h"

#include <android/asset_manager.h>
#include <android/asset_manager_jni.h>
#include <android/log.h>
#include <dirent.h>
#include <dlfcn.h>
#include <errno.h>
#include <fcntl.h>
#include <shadowhook.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <unistd.h>

#include <atomic>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

#define LOG_TAG "PlainAndEasyInjector"

namespace {

JavaVM* g_jvm = nullptr;
std::atomic<bool> g_bootstrapped{false};

typedef int (*Il2CppInitFn)(const char* domain_name);
Il2CppInitFn g_orig_il2cpp_init = nullptr;
void* g_il2cpp_init_stub = nullptr;

typedef int (*CoreClrInitializeFn)(
    const char* exePath,
    const char* appDomainFriendlyName,
    int propertyCount,
    const char** propertyKeys,
    const char** propertyValues,
    void** hostHandle,
    unsigned int* domainId);

typedef int (*CoreClrCreateDelegateFn)(
    void* hostHandle,
    unsigned int domainId,
    const char* entryPointAssemblyName,
    const char* entryPointTypeName,
    const char* entryPointMethodName,
    void** delegate);

typedef void (*CoreClrErrorWriterFn)(const char* message);
typedef unsigned int (*CoreClrSetErrorWriterFn)(CoreClrErrorWriterFn error_writer);
typedef bool (*ExternalAssemblyProbeFn)(const char* path, void** data, int64_t* size);

struct PaeHostRuntimeContract {
    size_t size;
    void* context;
    void* get_runtime_property;
    void* bundle_probe;
    void* pinvoke_override;
    ExternalAssemblyProbeFn external_assembly_probe;
    void* get_native_code_data;
};
static_assert(sizeof(PaeHostRuntimeContract) == 0x38, "Unexpected host_runtime_contract size");
static_assert(offsetof(PaeHostRuntimeContract, external_assembly_probe) == 0x28, "Unexpected external_assembly_probe offset");

typedef int (*ManagedInitializeFn)(const PaeNativeBridgeContext* ctx);

static std::string g_pae_dir;
static std::mutex g_probe_mutex;
static std::unordered_map<std::string, std::pair<void*, int64_t>> g_mapped_assemblies;

static bool pae_external_assembly_probe(const char* path, void** data, int64_t* size) {
    if (!path || !data || !size) return false;
    if (access(path, R_OK) == 0) return false;

    const char* slash = strrchr(path, '/');
    const char* name = slash ? (slash + 1) : path;
    if (!name || !name[0]) return false;

    std::string candidates[4] = {
        g_pae_dir + "/bcl/" + name,
        g_pae_dir + "/" + name,
        g_pae_dir + "/mods/" + name,
        g_pae_dir + "/stubs/" + name,
    };

    for (const auto& candidate : candidates) {
        if (access(candidate.c_str(), R_OK) != 0) continue;

        std::lock_guard<std::mutex> lock(g_probe_mutex);
        auto it = g_mapped_assemblies.find(candidate);
        if (it == g_mapped_assemblies.end()) {
            int fd = open(candidate.c_str(), O_RDONLY);
            if (fd < 0) continue;
            struct stat st{};
            if (fstat(fd, &st) != 0 || st.st_size <= 0) {
                close(fd);
                continue;
            }
            void* ptr = mmap(nullptr, static_cast<size_t>(st.st_size), PROT_READ, MAP_PRIVATE, fd, 0);
            close(fd);
            if (ptr == MAP_FAILED) continue;
            it = g_mapped_assemblies.emplace(candidate, std::make_pair(ptr, static_cast<int64_t>(st.st_size))).first;
        }

        *data = it->second.first;
        *size = it->second.second;
        __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
            "[PAE] external_assembly_probe resolved '%s' -> '%s' (%lld bytes)",
            path, candidate.c_str(), static_cast<long long>(it->second.second));
        return true;
    }

    return false;
}

static void pae_coreclr_error_writer(const char* message) {
    if (!message) return;
    __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE][CoreCLR] %s", message);
}

static void pae_log(int32_t priority, const char* message) {
    if (!message) return;
    __android_log_print(priority, LOG_TAG, "%s", message);
}

static void* pae_hook_func_addr(void* target_addr, void* new_addr, void** orig_addr, int32_t* out_errno) {
    void* stub = shadowhook_hook_func_addr(target_addr, new_addr, orig_addr);
    if (out_errno) {
        *out_errno = stub ? 0 : shadowhook_get_errno();
    }
    return stub;
}

static int32_t pae_unhook_func(void* stub) {
    return shadowhook_unhook(stub);
}

static bool mkdir_p(const std::string& path) {
    if (path.empty()) return false;
    std::string cur;
    cur.reserve(path.size());
    for (size_t i = 0; i < path.size(); ++i) {
        char c = path[i];
        cur.push_back(c);
        if (c == '/' && cur.size() > 1) {
            if (mkdir(cur.c_str(), 0755) != 0 && errno != EEXIST) {
                return false;
            }
        }
    }
    if (mkdir(cur.c_str(), 0755) != 0 && errno != EEXIST) {
        return false;
    }
    return true;
}

static bool read_asset_to_string(AAssetManager* mgr, const char* asset_path, std::string& out) {
    AAsset* asset = AAssetManager_open(mgr, asset_path, AASSET_MODE_STREAMING);
    if (!asset) return false;
    off_t len = AAsset_getLength(asset);
    out.resize(static_cast<size_t>(len));
    size_t offset = 0;
    while (offset < out.size()) {
        int r = AAsset_read(asset, out.data() + offset, out.size() - offset);
        if (r <= 0) break;
        offset += static_cast<size_t>(r);
    }
    out.resize(offset);
    AAsset_close(asset);
    return true;
}

static bool copy_asset_to_file(AAssetManager* mgr, const char* asset_path, const std::string& dest_path) {
    size_t slash = dest_path.find_last_of('/');
    if (slash != std::string::npos) {
        mkdir_p(dest_path.substr(0, slash));
    }
    AAsset* asset = AAssetManager_open(mgr, asset_path, AASSET_MODE_STREAMING);
    if (!asset) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Missing asset '%s'", asset_path);
        return false;
    }
    FILE* f = fopen(dest_path.c_str(), "wb");
    if (!f) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Failed to open '%s' for writing: %d", dest_path.c_str(), errno);
        AAsset_close(asset);
        return false;
    }
    char buf[32768];
    int r = 0;
    bool ok = true;
    while ((r = AAsset_read(asset, buf, sizeof(buf))) > 0) {
        if (fwrite(buf, 1, static_cast<size_t>(r), f) != static_cast<size_t>(r)) {
            ok = false;
            break;
        }
    }
    if (r < 0) ok = false;
    fclose(f);
    AAsset_close(asset);
    return ok;
}

static bool read_file_to_string(const std::string& path, std::string& out) {
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) return false;
    char buf[4096];
    out.clear();
    size_t n = 0;
    while ((n = fread(buf, 1, sizeof(buf), f)) > 0) {
        out.append(buf, n);
    }
    fclose(f);
    return true;
}

static bool write_string_to_file(const std::string& path, const std::string& content) {
    FILE* f = fopen(path.c_str(), "wb");
    if (!f) return false;
    size_t written = fwrite(content.data(), 1, content.size(), f);
    fclose(f);
    return written == content.size();
}

static void collect_dlls_in_dir(const std::string& dir, std::vector<std::string>& out) {
    DIR* d = opendir(dir.c_str());
    if (!d) return;
    struct dirent* ent = nullptr;
    while ((ent = readdir(d)) != nullptr) {
        const char* name = ent->d_name;
        if (strcmp(name, ".") == 0 || strcmp(name, "..") == 0) continue;
        size_t len = strlen(name);
        if (len > 4 && strcmp(name + len - 4, ".dll") == 0) {
            out.push_back(dir + "/" + name);
        }
    }
    closedir(d);
}

static std::string jstring_to_utf8(JNIEnv* env, jstring jstr) {
    if (!jstr) return {};
    const char* chars = env->GetStringUTFChars(jstr, nullptr);
    std::string result = chars ? chars : "";
    if (chars) env->ReleaseStringUTFChars(jstr, chars);
    return result;
}

static bool get_android_paths_and_extract(std::string& out_pae_dir, std::string& out_native_dir) {
    if (!g_jvm) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] JavaVM pointer is null");
        return false;
    }

    JNIEnv* env = nullptr;
    bool attached = false;
    jint get_res = g_jvm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6);
    if (get_res == JNI_EDETACHED) {
        if (g_jvm->AttachCurrentThread(&env, nullptr) != JNI_OK || !env) {
            __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] AttachCurrentThread failed");
            return false;
        }
        attached = true;
    } else if (get_res != JNI_OK || !env) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] GetEnv failed (%d)", get_res);
        return false;
    }

    bool ok = false;
    jclass activity_thread_cls = env->FindClass("android/app/ActivityThread");
    jobject app = nullptr;
    if (activity_thread_cls) {
        jmethodID cur_app_mid = env->GetStaticMethodID(activity_thread_cls, "currentApplication", "()Landroid/app/Application;");
        if (cur_app_mid) {
            app = env->CallStaticObjectMethod(activity_thread_cls, cur_app_mid);
        }
    }
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
    }

    if (!app) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] ActivityThread.currentApplication() returned null");
    } else {
        jclass app_cls = env->GetObjectClass(app);
        jmethodID get_files_mid = env->GetMethodID(app_cls, "getFilesDir", "()Ljava/io/File;");
        jmethodID get_appinfo_mid = env->GetMethodID(app_cls, "getApplicationInfo", "()Landroid/content/pm/ApplicationInfo;");
        jmethodID get_assets_mid = env->GetMethodID(app_cls, "getAssets", "()Landroid/content/res/AssetManager;");

        jobject files_dir_obj = env->CallObjectMethod(app, get_files_mid);
        jclass file_cls = env->GetObjectClass(files_dir_obj);
        jmethodID abs_path_mid = env->GetMethodID(file_cls, "getAbsolutePath", "()Ljava/lang/String;");
        auto files_jstr = static_cast<jstring>(env->CallObjectMethod(files_dir_obj, abs_path_mid));
        std::string files_dir = jstring_to_utf8(env, files_jstr);

        jobject appinfo_obj = env->CallObjectMethod(app, get_appinfo_mid);
        jclass appinfo_cls = env->GetObjectClass(appinfo_obj);
        jfieldID native_dir_fid = env->GetFieldID(appinfo_cls, "nativeLibraryDir", "Ljava/lang/String;");
        auto native_jstr = static_cast<jstring>(env->GetObjectField(appinfo_obj, native_dir_fid));
        out_native_dir = jstring_to_utf8(env, native_jstr);

        out_pae_dir = files_dir + "/pae";
        mkdir_p(out_pae_dir);
        mkdir_p(out_pae_dir + "/tmp");

        jobject asset_mgr_obj = env->CallObjectMethod(app, get_assets_mid);
        AAssetManager* mgr = AAssetManager_fromJava(env, asset_mgr_obj);
        if (!mgr) {
            __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] AAssetManager_fromJava returned null");
        } else {
            std::string asset_stamp, disk_stamp;
            read_asset_to_string(mgr, "pae/stamp.txt", asset_stamp);
            read_file_to_string(out_pae_dir + "/stamp.txt", disk_stamp);

            if (asset_stamp.empty() || asset_stamp != disk_stamp) {
                __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] Extracting assets/pae to %s", out_pae_dir.c_str());
                std::string manifest;
                if (!read_asset_to_string(mgr, "pae/files.txt", manifest)) {
                    __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Failed to read assets/pae/files.txt");
                } else {
                    ok = true;
                    size_t pos = 0;
                    int extracted = 0;
                    while (pos < manifest.size()) {
                        size_t nl = manifest.find('\n', pos);
                        if (nl == std::string::npos) nl = manifest.size();
                        std::string line = manifest.substr(pos, nl - pos);
                        pos = nl + 1;
                        while (!line.empty() && (line.back() == '\r' || line.back() == ' ')) line.pop_back();
                        if (line.empty()) continue;
                        std::string src = "pae/" + line;
                        std::string dst = out_pae_dir + "/" + line;
                        if (!copy_asset_to_file(mgr, src.c_str(), dst)) {
                            ok = false;
                            break;
                        }
                        extracted++;
                    }
                    if (ok && !asset_stamp.empty()) {
                        write_string_to_file(out_pae_dir + "/stamp.txt", asset_stamp);
                    }
                    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] Extracted %d asset files (ok=%d)", extracted, ok ? 1 : 0);
                }
            } else {
                __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] Using cached %s (stamp matched)", out_pae_dir.c_str());
                ok = true;
            }
        }
    }

    if (attached) {
        g_jvm->DetachCurrentThread();
    }
    return ok;
}

static void start_coreclr(const std::string& pae_dir, const std::string& native_dir) {
    void* il2cpp_handle = dlopen("libil2cpp.so", RTLD_NOLOAD | RTLD_NOW);
    if (!il2cpp_handle) {
        il2cpp_handle = dlopen((native_dir + "/libil2cpp.so").c_str(), RTLD_NOLOAD | RTLD_NOW);
    }
    void* il2cpp_base = nullptr;
    if (il2cpp_handle) {
        void* sym = dlsym(il2cpp_handle, "il2cpp_init");
        Dl_info info{};
        if (sym && dladdr(sym, &info)) {
            il2cpp_base = info.dli_fbase;
        }
    }
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
        "[PAE] libil2cpp.so handle=%p base=%p nativeDir=%s paeDir=%s",
        il2cpp_handle, il2cpp_base, native_dir.c_str(), pae_dir.c_str());

    std::string tmp_dir = pae_dir + "/tmp";
    mkdir(tmp_dir.c_str(), 0755);
    setenv("TMPDIR", tmp_dir.c_str(), 1);
    setenv("DOTNET_EnableDiagnostics", "0", 1);
    setenv("DOTNET_EnableCrashReport", "0", 1);
    setenv("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "1", 1);
    setenv("DOTNET_EnableWriteXorExecute", "0", 1);

    std::string clrjit_path = native_dir + "/libclrjit.so";
    void* clrjit_handle = dlopen(clrjit_path.c_str(), RTLD_NOW | RTLD_GLOBAL);
    if (!clrjit_handle) {
        __android_log_print(ANDROID_LOG_WARN, LOG_TAG, "[PAE] pre-dlopen(libclrjit.so) failed: %s", dlerror());
    }

    std::string coreclr_path = native_dir + "/libcoreclr.so";
    void* coreclr_handle = dlopen(coreclr_path.c_str(), RTLD_NOW | RTLD_GLOBAL);
    if (!coreclr_handle) {
        coreclr_handle = dlopen("libcoreclr.so", RTLD_NOW | RTLD_GLOBAL);
    }
    if (!coreclr_handle) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] dlopen(libcoreclr.so) failed: %s", dlerror());
        return;
    }

    auto init_fn = reinterpret_cast<CoreClrInitializeFn>(dlsym(coreclr_handle, "coreclr_initialize"));
    auto create_del_fn = reinterpret_cast<CoreClrCreateDelegateFn>(dlsym(coreclr_handle, "coreclr_create_delegate"));
    auto set_err_fn = reinterpret_cast<CoreClrSetErrorWriterFn>(dlsym(coreclr_handle, "coreclr_set_error_writer"));
    if (!init_fn || !create_del_fn) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Missing coreclr_initialize/coreclr_create_delegate");
        return;
    }
    if (set_err_fn) {
        set_err_fn(&pae_coreclr_error_writer);
    }

    std::vector<std::string> dlls;
    collect_dlls_in_dir(pae_dir + "/bcl", dlls);
    collect_dlls_in_dir(pae_dir, dlls);
    collect_dlls_in_dir(pae_dir + "/mods", dlls);
    collect_dlls_in_dir(pae_dir + "/stubs", dlls);

    std::string tpa;
    for (size_t i = 0; i < dlls.size(); ++i) {
        if (i > 0) tpa.push_back(':');
        tpa += dlls[i];
    }

    std::string app_paths = pae_dir + ":" + pae_dir + "/mods:" + pae_dir + "/stubs:" + pae_dir + "/bcl";
    std::string native_dirs = native_dir + ":" + pae_dir;
    std::string runtime_dll = pae_dir + "/PlainAndEasyInjector.Il2Cpp.Runtime.dll";
    std::string corelib_dll = pae_dir + "/bcl/System.Private.CoreLib.dll";
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
        "[PAE] CoreCLR precheck: corelib=%d runtime=%d clrjit=%p dlls=%zu",
        access(corelib_dll.c_str(), R_OK),
        access(runtime_dll.c_str(), R_OK),
        clrjit_handle,
        dlls.size());

    g_pae_dir = pae_dir;
    static PaeHostRuntimeContract g_host_contract{};
    g_host_contract = PaeHostRuntimeContract{};
    g_host_contract.size = sizeof(PaeHostRuntimeContract);
    g_host_contract.external_assembly_probe = &pae_external_assembly_probe;

    char contract_ptr[32];
    snprintf(contract_ptr, sizeof(contract_ptr), "0x%llx",
        static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(&g_host_contract)));

    const char* keys[] = {
        "TRUSTED_PLATFORM_ASSEMBLIES",
        "APP_PATHS",
        "NATIVE_DLL_SEARCH_DIRECTORIES",
        "System.Globalization.Invariant",
        "HOST_RUNTIME_CONTRACT",
    };
    const char* values[] = {
        tpa.c_str(),
        app_paths.c_str(),
        native_dirs.c_str(),
        "true",
        contract_ptr,
    };

    void* host_handle = nullptr;
    unsigned int domain_id = 0;
    int hr = init_fn(
        runtime_dll.c_str(),
        "PlainAndEasyInjector",
        5,
        keys,
        values,
        &host_handle,
        &domain_id);

    if (hr < 0) {
        if (set_err_fn) set_err_fn(nullptr);
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] coreclr_initialize failed: 0x%08x (dlls=%zu)", hr, dlls.size());
        return;
    }
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] CoreCLR initialized (domainId=%u, tpa_dlls=%zu)", domain_id, dlls.size());

    ManagedInitializeFn managed_init = nullptr;
    hr = create_del_fn(
        host_handle,
        domain_id,
        "PlainAndEasyInjector.Il2Cpp.Runtime",
        "PlainAndEasyInjector.Il2Cpp.Runtime.PaeIl2CppBootstrap",
        "Initialize",
        reinterpret_cast<void**>(&managed_init));

    if (set_err_fn) {
        set_err_fn(nullptr);
    }

    if (hr < 0 || !managed_init) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] coreclr_create_delegate(Initialize) failed: 0x%08x", hr);
        return;
    }

    PaeNativeBridgeContext ctx{};
    ctx.struct_size = sizeof(PaeNativeBridgeContext);
    ctx.libil2cpp_handle = il2cpp_handle;
    ctx.libil2cpp_base = il2cpp_base;
    ctx.pae_dir = pae_dir.c_str();
    ctx.hook_func_addr = &pae_hook_func_addr;
    ctx.unhook_func = &pae_unhook_func;
    ctx.log_fn = &pae_log;

    int init_rc = managed_init(&ctx);
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] PaeIl2CppBootstrap.Initialize returned %d", init_rc);
}

static int pae_hook_il2cpp_init(const char* domain_name) {
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] il2cpp_init intercepted (domain=%s)", domain_name ? domain_name : "<null>");
    int res = g_orig_il2cpp_init ? g_orig_il2cpp_init(domain_name) : 0;

    if (!g_bootstrapped.exchange(true)) {
        std::string pae_dir, native_dir;
        if (get_android_paths_and_extract(pae_dir, native_dir)) {
            start_coreclr(pae_dir, native_dir);
        } else {
            __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Aborting CoreCLR startup because path/extraction failed");
        }
    }
    return res;
}

static void pae_on_il2cpp_hooked(
    int error_number,
    const char* lib_name,
    const char* sym_name,
    void* sym_addr,
    void* /*new_addr*/,
    void* /*orig_addr*/,
    void* /*arg*/) {
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
        "[PAE] ShadowHook callback: err=%d lib=%s sym=%s addr=%p",
        error_number, lib_name ? lib_name : "", sym_name ? sym_name : "", sym_addr);
}

}  // namespace

extern "C" void pae_on_jni_onload(JavaVM* vm) {
    g_jvm = vm;
    int init_rc = shadowhook_init(SHADOWHOOK_MODE_UNIQUE, true);
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
        "[PAE] shadowhook_init rc=%d (%s) version=%s",
        init_rc, shadowhook_to_errmsg(init_rc), shadowhook_get_version());

    g_il2cpp_init_stub = shadowhook_hook_sym_name_callback(
        "libil2cpp.so",
        "il2cpp_init",
        reinterpret_cast<void*>(&pae_hook_il2cpp_init),
        reinterpret_cast<void**>(&g_orig_il2cpp_init),
        &pae_on_il2cpp_hooked,
        nullptr);

    if (!g_il2cpp_init_stub) {
        int err = shadowhook_get_errno();
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG,
            "[PAE] shadowhook_hook_sym_name_callback(il2cpp_init) failed: %d (%s)",
            err, shadowhook_to_errmsg(err));
    } else {
        __android_log_print(ANDROID_LOG_INFO, LOG_TAG,
            "[PAE] Pending/active hook installed on libil2cpp.so!il2cpp_init (stub=%p)",
            g_il2cpp_init_stub);
    }
}
