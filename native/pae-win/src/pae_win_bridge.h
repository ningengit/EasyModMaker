#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef void (*PaeLogFn)(int32_t priority, const char* message);
typedef void* (*PaeHookAddrFn)(void* target_addr, void* new_addr, void** orig_addr, int32_t* out_errno);
typedef int32_t (*PaeUnhookFn)(void* stub);

// Binary-compatible with PlainAndEasyInjector.Il2Cpp.Runtime.PaeNativeBridgeContext.
typedef struct PaeNativeBridgeContext {
    uint32_t struct_size;
    void* libil2cpp_handle;
    void* libil2cpp_base;
    const char* pae_dir;
    PaeHookAddrFn hook_func_addr;
    PaeUnhookFn unhook_func;
    PaeLogFn log_fn;
} PaeNativeBridgeContext;

void pae_win_on_process_attach(void* proxy_module);

#ifdef __cplusplus
}
#endif
