#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include "pae_win_bridge.h"

namespace {

INIT_ONCE g_versionInitOnce = INIT_ONCE_STATIC_INIT;
HMODULE g_realVersion = nullptr;

struct RealVersionProcs {
    BOOL(WINAPI* GetFileVersionInfoA)(LPCSTR, DWORD, DWORD, LPVOID);
    BOOL(WINAPI* GetFileVersionInfoByHandle)(DWORD, HANDLE, LPVOID*, PDWORD);
    BOOL(WINAPI* GetFileVersionInfoExA)(DWORD, LPCSTR, DWORD, DWORD, LPVOID);
    BOOL(WINAPI* GetFileVersionInfoExW)(DWORD, LPCWSTR, DWORD, DWORD, LPVOID);
    DWORD(WINAPI* GetFileVersionInfoSizeA)(LPCSTR, LPDWORD);
    DWORD(WINAPI* GetFileVersionInfoSizeExA)(DWORD, LPCSTR, LPDWORD);
    DWORD(WINAPI* GetFileVersionInfoSizeExW)(DWORD, LPCWSTR, LPDWORD);
    DWORD(WINAPI* GetFileVersionInfoSizeW)(LPCWSTR, LPDWORD);
    BOOL(WINAPI* GetFileVersionInfoW)(LPCWSTR, DWORD, DWORD, LPVOID);
    DWORD(WINAPI* VerFindFileA)(DWORD, LPCSTR, LPCSTR, LPCSTR, LPSTR, PUINT, LPSTR, PUINT);
    DWORD(WINAPI* VerFindFileW)(DWORD, LPCWSTR, LPCWSTR, LPCWSTR, LPWSTR, PUINT, LPWSTR, PUINT);
    DWORD(WINAPI* VerInstallFileA)(DWORD, LPCSTR, LPCSTR, LPCSTR, LPCSTR, LPCSTR, LPSTR, PUINT);
    DWORD(WINAPI* VerInstallFileW)(DWORD, LPCWSTR, LPCWSTR, LPCWSTR, LPCWSTR, LPCWSTR, LPWSTR, PUINT);
    DWORD(WINAPI* VerLanguageNameA)(DWORD, LPSTR, DWORD);
    DWORD(WINAPI* VerLanguageNameW)(DWORD, LPWSTR, DWORD);
    BOOL(WINAPI* VerQueryValueA)(LPCVOID, LPCSTR, LPVOID*, PUINT);
    BOOL(WINAPI* VerQueryValueW)(LPCVOID, LPCWSTR, LPVOID*, PUINT);
};

RealVersionProcs g_procs{};

BOOL CALLBACK InitRealVersionCallback(PINIT_ONCE, PVOID, PVOID*) {
    wchar_t sysDir[MAX_PATH]{};
    UINT len = GetSystemDirectoryW(sysDir, MAX_PATH);
    if (len == 0 || len + 16 >= MAX_PATH) {
        return FALSE;
    }

    wchar_t path[MAX_PATH]{};
    lstrcpyW(path, sysDir);
    if (path[len - 1] != L'\\') {
        lstrcatW(path, L"\\");
    }
    lstrcatW(path, L"version.dll");

    g_realVersion = LoadLibraryW(path);
    if (!g_realVersion) {
        return FALSE;
    }

    auto resolve = [](const char* name) -> FARPROC {
        return GetProcAddress(g_realVersion, name);
    };

    g_procs.GetFileVersionInfoA = reinterpret_cast<decltype(g_procs.GetFileVersionInfoA)>(resolve("GetFileVersionInfoA"));
    g_procs.GetFileVersionInfoByHandle = reinterpret_cast<decltype(g_procs.GetFileVersionInfoByHandle)>(resolve("GetFileVersionInfoByHandle"));
    g_procs.GetFileVersionInfoExA = reinterpret_cast<decltype(g_procs.GetFileVersionInfoExA)>(resolve("GetFileVersionInfoExA"));
    g_procs.GetFileVersionInfoExW = reinterpret_cast<decltype(g_procs.GetFileVersionInfoExW)>(resolve("GetFileVersionInfoExW"));
    g_procs.GetFileVersionInfoSizeA = reinterpret_cast<decltype(g_procs.GetFileVersionInfoSizeA)>(resolve("GetFileVersionInfoSizeA"));
    g_procs.GetFileVersionInfoSizeExA = reinterpret_cast<decltype(g_procs.GetFileVersionInfoSizeExA)>(resolve("GetFileVersionInfoSizeExA"));
    g_procs.GetFileVersionInfoSizeExW = reinterpret_cast<decltype(g_procs.GetFileVersionInfoSizeExW)>(resolve("GetFileVersionInfoSizeExW"));
    g_procs.GetFileVersionInfoSizeW = reinterpret_cast<decltype(g_procs.GetFileVersionInfoSizeW)>(resolve("GetFileVersionInfoSizeW"));
    g_procs.GetFileVersionInfoW = reinterpret_cast<decltype(g_procs.GetFileVersionInfoW)>(resolve("GetFileVersionInfoW"));
    g_procs.VerFindFileA = reinterpret_cast<decltype(g_procs.VerFindFileA)>(resolve("VerFindFileA"));
    g_procs.VerFindFileW = reinterpret_cast<decltype(g_procs.VerFindFileW)>(resolve("VerFindFileW"));
    g_procs.VerInstallFileA = reinterpret_cast<decltype(g_procs.VerInstallFileA)>(resolve("VerInstallFileA"));
    g_procs.VerInstallFileW = reinterpret_cast<decltype(g_procs.VerInstallFileW)>(resolve("VerInstallFileW"));
    g_procs.VerLanguageNameA = reinterpret_cast<decltype(g_procs.VerLanguageNameA)>(resolve("VerLanguageNameA"));
    g_procs.VerLanguageNameW = reinterpret_cast<decltype(g_procs.VerLanguageNameW)>(resolve("VerLanguageNameW"));
    g_procs.VerQueryValueA = reinterpret_cast<decltype(g_procs.VerQueryValueA)>(resolve("VerQueryValueA"));
    g_procs.VerQueryValueW = reinterpret_cast<decltype(g_procs.VerQueryValueW)>(resolve("VerQueryValueW"));
    return TRUE;
}

inline const RealVersionProcs& Procs() {
    InitOnceExecuteOnce(&g_versionInitOnce, InitRealVersionCallback, nullptr, nullptr);
    return g_procs;
}

} // namespace

extern "C" {

BOOL WINAPI PaeProxy_GetFileVersionInfoA(LPCSTR lptstrFilename, DWORD dwHandle, DWORD dwLen, LPVOID lpData) {
    auto fn = Procs().GetFileVersionInfoA;
    return fn ? fn(lptstrFilename, dwHandle, dwLen, lpData) : FALSE;
}

BOOL WINAPI PaeProxy_GetFileVersionInfoByHandle(DWORD dwFlags, HANDLE hFile, LPVOID* lplpData, PDWORD lpdwSize) {
    auto fn = Procs().GetFileVersionInfoByHandle;
    return fn ? fn(dwFlags, hFile, lplpData, lpdwSize) : FALSE;
}

BOOL WINAPI PaeProxy_GetFileVersionInfoExA(DWORD dwFlags, LPCSTR lpwstrFilename, DWORD dwHandle, DWORD dwLen, LPVOID lpData) {
    auto fn = Procs().GetFileVersionInfoExA;
    return fn ? fn(dwFlags, lpwstrFilename, dwHandle, dwLen, lpData) : FALSE;
}

BOOL WINAPI PaeProxy_GetFileVersionInfoExW(DWORD dwFlags, LPCWSTR lpwstrFilename, DWORD dwHandle, DWORD dwLen, LPVOID lpData) {
    auto fn = Procs().GetFileVersionInfoExW;
    return fn ? fn(dwFlags, lpwstrFilename, dwHandle, dwLen, lpData) : FALSE;
}

DWORD WINAPI PaeProxy_GetFileVersionInfoSizeA(LPCSTR lptstrFilename, LPDWORD lpdwHandle) {
    auto fn = Procs().GetFileVersionInfoSizeA;
    return fn ? fn(lptstrFilename, lpdwHandle) : 0;
}

DWORD WINAPI PaeProxy_GetFileVersionInfoSizeExA(DWORD dwFlags, LPCSTR lpwstrFilename, LPDWORD lpdwHandle) {
    auto fn = Procs().GetFileVersionInfoSizeExA;
    return fn ? fn(dwFlags, lpwstrFilename, lpdwHandle) : 0;
}

DWORD WINAPI PaeProxy_GetFileVersionInfoSizeExW(DWORD dwFlags, LPCWSTR lpwstrFilename, LPDWORD lpdwHandle) {
    auto fn = Procs().GetFileVersionInfoSizeExW;
    return fn ? fn(dwFlags, lpwstrFilename, lpdwHandle) : 0;
}

DWORD WINAPI PaeProxy_GetFileVersionInfoSizeW(LPCWSTR lptstrFilename, LPDWORD lpdwHandle) {
    auto fn = Procs().GetFileVersionInfoSizeW;
    return fn ? fn(lptstrFilename, lpdwHandle) : 0;
}

BOOL WINAPI PaeProxy_GetFileVersionInfoW(LPCWSTR lptstrFilename, DWORD dwHandle, DWORD dwLen, LPVOID lpData) {
    auto fn = Procs().GetFileVersionInfoW;
    return fn ? fn(lptstrFilename, dwHandle, dwLen, lpData) : FALSE;
}

DWORD WINAPI PaeProxy_VerFindFileA(
    DWORD uFlags, LPCSTR szFileName, LPCSTR szWinDir, LPCSTR szAppDir,
    LPSTR szCurDir, PUINT puCurDirLen, LPSTR szDestDir, PUINT puDestDirLen) {
    auto fn = Procs().VerFindFileA;
    return fn ? fn(uFlags, szFileName, szWinDir, szAppDir, szCurDir, puCurDirLen, szDestDir, puDestDirLen) : 0;
}

DWORD WINAPI PaeProxy_VerFindFileW(
    DWORD uFlags, LPCWSTR szFileName, LPCWSTR szWinDir, LPCWSTR szAppDir,
    LPWSTR szCurDir, PUINT puCurDirLen, LPWSTR szDestDir, PUINT puDestDirLen) {
    auto fn = Procs().VerFindFileW;
    return fn ? fn(uFlags, szFileName, szWinDir, szAppDir, szCurDir, puCurDirLen, szDestDir, puDestDirLen) : 0;
}

DWORD WINAPI PaeProxy_VerInstallFileA(
    DWORD uFlags, LPCSTR szSrcFileName, LPCSTR szDestFileName, LPCSTR szSrcDir,
    LPCSTR szDestDir, LPCSTR szCurDir, LPSTR szTmpFile, PUINT puTmpFileLen) {
    auto fn = Procs().VerInstallFileA;
    return fn ? fn(uFlags, szSrcFileName, szDestFileName, szSrcDir, szDestDir, szCurDir, szTmpFile, puTmpFileLen) : 0;
}

DWORD WINAPI PaeProxy_VerInstallFileW(
    DWORD uFlags, LPCWSTR szSrcFileName, LPCWSTR szDestFileName, LPCWSTR szSrcDir,
    LPCWSTR szDestDir, LPCWSTR szCurDir, LPWSTR szTmpFile, PUINT puTmpFileLen) {
    auto fn = Procs().VerInstallFileW;
    return fn ? fn(uFlags, szSrcFileName, szDestFileName, szSrcDir, szDestDir, szCurDir, szTmpFile, puTmpFileLen) : 0;
}

DWORD WINAPI PaeProxy_VerLanguageNameA(DWORD wLang, LPSTR szLang, DWORD cchLang) {
    auto fn = Procs().VerLanguageNameA;
    return fn ? fn(wLang, szLang, cchLang) : 0;
}

DWORD WINAPI PaeProxy_VerLanguageNameW(DWORD wLang, LPWSTR szLang, DWORD cchLang) {
    auto fn = Procs().VerLanguageNameW;
    return fn ? fn(wLang, szLang, cchLang) : 0;
}

BOOL WINAPI PaeProxy_VerQueryValueA(LPCVOID pBlock, LPCSTR lpSubBlock, LPVOID* lplpBuffer, PUINT puLen) {
    auto fn = Procs().VerQueryValueA;
    return fn ? fn(pBlock, lpSubBlock, lplpBuffer, puLen) : FALSE;
}

BOOL WINAPI PaeProxy_VerQueryValueW(LPCVOID pBlock, LPCWSTR lpSubBlock, LPVOID* lplpBuffer, PUINT puLen) {
    auto fn = Procs().VerQueryValueW;
    return fn ? fn(pBlock, lpSubBlock, lplpBuffer, puLen) : FALSE;
}

} // extern "C"

BOOL WINAPI DllMain(HMODULE hModule, DWORD ulReason, LPVOID) {
    if (ulReason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(hModule);
        pae_win_on_process_attach(hModule);
    }
    return TRUE;
}
