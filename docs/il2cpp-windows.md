# Windows x64 IL2CPP Modding (`PlainAndEasyInjector.Il2Cpp`)

Clean-room code modding support for standalone Windows x64 (`win-x64`) Unity IL2CPP games, preserving the same `PlainAndEasyInjector` C# API used on Mono (`Patcher.Open`, `Method<T>`, `AddBeforeRun`, `AddAfterRun`, `ModifyArgs`, `SetStringInMethod`, `MemberAccess`, `RunAtGameStart`, `Save`, `Install`).

## Architecture

- **Clean-room permissive stack:** No LGPL dependencies (`Il2CppInterop` is not used). Native hooking on Windows x64 uses BSD-2-Clause **MinHook (v1.3.4)**, desktop .NET hosting uses MIT-licensed **`hostfxr` / `nethost`**, x86-64 disassembly uses MIT-licensed **`Iced.Intel`**, and metadata/PE lifting uses `Il2CppStudio.Core`.
- **Native drop-in proxy (`native/pae-win` -> `version.dll`):**
  - Exports all 17 `version.dll` symbols forwarded safely to `%SystemRoot%\System32\version.dll`.
  - Hooks `LoadLibraryW` / `LoadLibraryExW` / `LoadLibraryA` / `LoadLibraryExA` in `UnityPlayer.dll` and the game executable IAT so `GameAssembly.dll` is intercepted as soon as Unity loads it.
  - Hooks `il2cpp_init` with MinHook, boots `.NET 11` CoreCLR in-process via `nethost` / `hostfxr`, and calls `[UnmanagedCallersOnly] PaeIl2CppBootstrap.InitializeNative`.
- **Managed runtime & offline patcher:**
  - `src/PlainAndEasyInjector.Il2Cpp`: `WindowsIl2CppLocator`, `X64StringLiteralScanner` / `Il2CppStringLiteralScanner`, `Il2CppWindowsBackend`, `Il2CppStubGenerator`, and `GlobalMetadataPatcher`.
  - `src/PlainAndEasyInjector.Il2Cpp.Runtime`: Unified in-game CoreCLR bootstrapper (`PaeIl2CppBootstrap`), `DynamicMethod` trampoline engine (`Il2CppHookEngine`), `Il2CppApi`, `IMemberAccessBackend`, and `StringSlotGuard`.

---

## Prerequisites

1. **.NET 11 SDK / Desktop Runtime (`win-x64`)** installed on the machine (so `hostfxr` / `Microsoft.NETCore.App` `11.0.0` can be resolved at game startup; configure via `Il2CppWindowsOptions.DotNetRuntimeVersion` if needed).
2. **Native proxy DLL (`version.dll`):** When building from source, build `native/pae-win` with Visual Studio 2022/2026 C++ toolset (MSVC x64) + CMake + Ninja (MinHook v1.3.4 under `native/pae-win/third_party/minhook`), outputting `native/pae-win/build/x64/version.dll` (or override via `Il2CppWindowsOptions.NativeBuildDir` / `PAE_WIN_NATIVE_DIR`).

---

## 1. Generate Publicized Game Stubs

Point `PlainAndEasyInjector.Il2Cpp gen-stubs` at either the standalone Windows game folder (containing `GameAssembly.dll` and `*_Data\il2cpp_data\Metadata\global-metadata.dat`) or `GameAssembly.dll` directly:

```powershell
dotnet run --project src\PlainAndEasyInjector.Il2Cpp -- gen-stubs `
  --input C:\Path\To\GameFolder `
  --output C:\Path\To\stubs
```

Reference `C:\Path\To\stubs\*.dll` (`<Private>false</Private>`) alongside `PlainAndEasyInjector` and `PlainAndEasyInjector.Il2Cpp` in your mod project.

---

## 2. Write & Stage / Install Your Mod

Call `Il2CppBackendRegistration.EnsureRegistered()` and `Patcher.Open(gameDir)` (or `Patcher.Open(gameAssemblyDllPath)`). Keep types referencing `<Private>false</Private>` stubs inside a `[MethodImpl(MethodImplOptions.NoInlining)]` helper called after `Patcher.Open(...)` (when `Il2CppBackendBase` registers its stub resolver):

```csharp
using System.Runtime.CompilerServices;
using PlainAndEasyInjector;
using PlainAndEasyInjector.Il2Cpp;
using PlainAndEasyInjector.Logging;

Il2CppBackendRegistration.EnsureRegistered();
Il2CppWindowsOptions.StubsDir = @"C:\Path\To\stubs";

using var patcher = Patcher.Open(@"C:\Path\To\GameFolder");
ApplyMod(patcher);

// Option A: stage mod payload into a separate directory (set copyGameFiles: true for a full runnable copy)
// patcher.Save(@"C:\Path\To\OutputDir", copyGameFiles: true);

// Option B: install directly into the opened game directory (backing up global-metadata.dat if patched)
patcher.Install();

[MethodImpl(MethodImplOptions.NoInlining)]
static void ApplyMod(Patcher patcher)
{
    patcher.RunAtGameStart(() =>
    {
        PaeLog.Write(LogLevel.Info, "MyMod", "Initialized inside GameAssembly!");
    }, "MyModStart");

    patcher.Method<PlayerController>("Update")
           .AddBeforeRun((PlayerController self) =>
           {
               string goName = self.CallMethod<string>("get_name");
               PaeLog.Write(LogLevel.Info, "MyMod", $"Player GO={goName}");
           });

    patcher.SetStringInMethod<TitleScreen>("Start", "Play", "Play (Modded)");
}
```

### Staged Game Directory Layout

Running `patcher.Install()` (or `patcher.Save(...)`) creates the following layout in the target game folder:

```text
<GameDir>\
  version.dll                                         # Native proxy & CoreCLR host
  _PlainAndEasyInjector_backup\
    global-metadata.dat                               # Original backup (created when Tier 1 metadata patching runs)
  <Game>_Data\il2cpp_data\Metadata\global-metadata.dat
  pae\
    load_order.txt                                    # Optional mod load order (one <ModName> per line; '#' comments)
    PlainAndEasyInjector.Il2Cpp.Runtime.dll
    PlainAndEasyInjector.Il2Cpp.Runtime.runtimeconfig.json
    PlainAndEasyInjector.dll
    pae_native.log                                    # Native MinHook + hostfxr boot log
    LogOutput.log                                     # Runtime & hook installation log
    ModOutput.log                                     # Managed mod PaeLog / ModLogger output
    mods\
      <ModName>\
        hooks.json                                    # Per-mod hook, startup, and Tier-2 slot guard manifest
        <ModName>.dll                                 # Mod assembly and non-shared dependencies
    stubs\
      Assembly-CSharp.dll ...
```

### Multi-Mod Support & Uninstalling

- `patcher.Install()` is **additive**: installing a second mod adds `pae\mods\<SecondMod>\` while preserving existing mods and any untouched `_PlainAndEasyInjector_backup\global-metadata.dat` backup. Reinstalling the same `<ModName>` replaces only its folder.
- Override `<ModName>` via `Il2CppOptions.ModName` or `Il2CppWindowsOptions.ModName` (defaults to the first mod assembly name).
- At startup, mods load in alphabetical order (or per `pae\load_order.txt`). Shared hook targets use one native detour per RVA and chain `Before` / `ModifyArgs` / `After` handlers across mods with per-mod error isolation.
- Remove a single mod with `Patcher.UninstallMod(gameDir, "<ModName>")`.

### Known Limitations

- **Value-type instance hooks:** Hooking instance methods declared on structs/value types is not supported (`ValidateBeforeAfterRules` rejects non-static value-type hooks).
- **AOT-stripped generics / ungenerated methods:** Calling an AOT generic instantiation via `MemberAccess` that was never compiled into `GameAssembly.dll` raises Unity/IL2CPP `ExecutionEngineException`.
- **In-place `Install()` metadata backup:** Tier-1 `SetStringInMethod` edits overwrite `<Game>_Data\il2cpp_data\Metadata\global-metadata.dat` after saving an untouched copy to `_PlainAndEasyInjector_backup\global-metadata.dat`. Restore that backup before re-running with different Tier-1 literals if an earlier literal is no longer present.
- **Anti-cheat / online integrity:** Designed for offline single-player Unity IL2CPP games only; anti-cheat or integrity checks may block `version.dll` proxy loading or `global-metadata.dat` edits.
