#include "pae_bridge.h"

#include <android/log.h>
#include <dlfcn.h>
#include <string>

#define LOG_TAG "PlainAndEasyInjector"

typedef jint (*JniOnLoadFn)(JavaVM* vm, void* reserved);

static void* open_orig_main_so() {
    void* handle = dlopen("libmain_orig.so", RTLD_NOW | RTLD_GLOBAL);
    if (handle) {
        return handle;
    }

    Dl_info info{};
    if (dladdr(reinterpret_cast<void*>(&open_orig_main_so), &info) && info.dli_fname) {
        std::string self_path(info.dli_fname);
        size_t slash = self_path.find_last_of('/');
        if (slash != std::string::npos) {
            std::string sibling = self_path.substr(0, slash + 1) + "libmain_orig.so";
            handle = dlopen(sibling.c_str(), RTLD_NOW | RTLD_GLOBAL);
            if (handle) {
                return handle;
            }
        }
    }
    return nullptr;
}

extern "C" JNIEXPORT jint JNICALL JNI_OnLoad(JavaVM* vm, void* reserved) {
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] libmain.so proxy JNI_OnLoad entered");
    pae_on_jni_onload(vm);

    void* orig_handle = open_orig_main_so();
    if (!orig_handle) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] Failed to load libmain_orig.so: %s", dlerror());
        return JNI_ERR;
    }

    auto orig_onload = reinterpret_cast<JniOnLoadFn>(dlsym(orig_handle, "JNI_OnLoad"));
    if (!orig_onload) {
        __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, "[PAE] JNI_OnLoad missing in libmain_orig.so: %s", dlerror());
        return JNI_ERR;
    }

    jint res = orig_onload(vm, reserved);
    __android_log_print(ANDROID_LOG_INFO, LOG_TAG, "[PAE] libmain_orig.so JNI_OnLoad returned 0x%x", res);
    return res;
}
