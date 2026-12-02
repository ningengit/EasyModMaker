# Linux x64 IL2CPP Modding (`PlainAndEasyInjector.Il2Cpp`)

Clean-room code modding support for standalone Linux x64 (`linux-x64`) Unity IL2CPP games, preserving the same `PlainAndEasyInjector` C# API used on Mono, Android ARM64, and Windows x64 (`Patcher.Open`, `Method<T>`, `AddBeforeRun`, `AddAfterRun`, `ModifyArgs`, `SetStringInMethod`, `MemberAccess`, `RunAtGameStart`, `Save`, `Install`).

## Architecture

- **Clean-room permissive stack:** No LGPL dependencies (`Il2CppInterop` is not used). Native hooking on Linux x64 uses BSL-1.0 **SafetyHook (v0.6.4)** with MIT-licensed **Zydis**, desktop .NET hosting uses MIT-licensed **`hostfxr` / `nethost`**, x86-64 disassembly uses MIT-licensed **`Iced.Intel`**, and metadata/ELF lifting uses `Il2CppStudio.Core`.
- **Native `LD_PRELOAD` bootstrapper (`native/pae-linux` -> `libpae_linux.so`):**
  - Intercepts `dlopen` (`dlsym(RTLD_NEXT, "dlopen")`) and checks already-loaded shared objects via `dl_iterate_phdr` to locate `GameAssembly.so`.
  - Hooks `il2cpp_init` with `safetyhook::InlineHook`; after original `il2cpp_init`, boots `.NET 11` CoreCLR once via `libnethost.a` / `libhostfxr.so` and invokes `[UnmanagedCallersOnly] PaeIl2CppBootstrap.InitializeNative`.
- **Managed runtime & offline patcher:**
  - `src/PlainAndEasyInjector.Il2Cpp`: `LinuxIl2CppLocator`, `X64StringLiteralScanner` (System V AMD64 ABI + `.got`-indirect tracking) / `Il2CppStringLiteralScanner`, `Il2CppLinuxBackend`, `Il2CppStubGenerator`, and `GlobalMetadataPatcher`.
  - `src/PlainAndEasyInjector.Il2Cpp.Runtime`: Shared in-game CoreCLR bootstrapper (`PaeIl2CppBootstrap`), `DynamicMethod` trampoline engine (`Il2CppHookEngine`), `Il2CppApi`, `IMemberAccessBackend`, and `StringSlotGuard`.

---

## Prerequisites & Building `native/pae-linux`

1. **.NET 11 SDK / Runtime (`linux-x64`)** installed on the Linux machine (so `libhostfxr.so`, `libnethost.a`, `nethost.h`, and `Microsoft.NETCore.App` `11.0.0` are present; configure via `Il2CppLinuxOptions.DotNetRuntimeVersion` if needed).
2. **CMake 3.22+ and C++20 compiler (`g++` or `clang++`)** to build `native/pae-linux/build/x64/libpae_linux.so`:

```bash
cmake -S native/pae-linux -B native/pae-linux/build/x64 -DCMAKE_BUILD_TYPE=Release
cmake --build native/pae-linux/build/x64 --parallel
```

> Pass `-DDOTNET_HOST_DIR=/path/to/packs/Microsoft.NETCore.App.Host.linux-x64/<ver>/runtimes/linux-x64/native` if `libnethost.a` is installed in a non-standard directory. Override at staging time via `Il2CppLinuxOptions.NativeBuildDir` or `PAE_LINUX_NATIVE_DIR`. Setting `Il2CppLinuxOptions.RequireNativeLibrary = true` enforces that `libpae_linux.so` must exist during `Save`/`Install`.

---

## 1. Generate Publicized Game Stubs

Point `PlainAndEasyInjector.Il2Cpp gen-stubs` at any standalone Linux IL2CPP game folder (containing `GameAssembly.so` and `*_Data/il2cpp_data/Metadata/global-metadata.dat`) or directly at `GameAssembly.so`:

```bash
dotnet run --project src/PlainAndEasyInjector.Il2Cpp -- gen-stubs \
  --input /path/to/GameFolder \
  --output /path/to/stubs
```

Reference `/path/to/stubs/*.dll` (`<Private>false</Private>`) alongside `PlainAndEasyInjector` and `PlainAndEasyInjector.Il2Cpp` in your mod project.

---

## 2. Write & Stage / Install Your Mod

Call `Il2CppBackendRegistration.EnsureRegistered()` and `Patcher.Open(gameDir)` (or `Patcher.Open(gameAssemblySoPath)`). Place code referencing `<Private>false</Private>` stubs inside a `[MethodImpl(MethodImplOptions.NoInlining)]` helper invoked after `Patcher.Open(...)`:

```csharp
using System.Runtime.CompilerServices;
using PlainAndEasyInjector;
using PlainAndEasyInjector.Il2Cpp;
using PlainAndEasyInjector.Logging;

Il2CppBackendRegistration.EnsureRegistered();
Il2CppLinuxOptions.StubsDir = @"/path/to/stubs";

using var patcher = Patcher.Open(@"/path/to/GameFolder");
ApplyMod(patcher);

// Option A: stage mod payload into a separate directory (set copyGameFiles: true for a full runnable copy)
// patcher.Save(@"/path/to/OutputDir", copyGameFiles: true);

// Option B: install directly into the game directory and generate run_modded.sh
patcher.Install();

[MethodImpl(MethodImplOptions.NoInlining)]
static void ApplyMod(Patcher patcher)
{
    patcher.RunAtGameStart(() =>
    {
        PaeLog.Write(LogLevel.Info, "MyMod", "Initialized inside GameAssembly.so!");
    }, "MyModStart");

    patcher.Method<TMPro.TMP_Text>("set_text")
           .Args<string>()
           .ModifyArgs<string>((TMPro.TMP_Text self, ref string value) =>
           {
               value = value.ToUpperInvariant();
           });

    patcher.SetStringInMethod<TitleScreen>("Start", "Play", "Play (Modded)");
}
```

### Staged Game Directory Layout & Launch

Running `patcher.Install()` (or `patcher.Save(...)`) creates:

```text
<GameDir>/
  libpae_linux.so                                     # Native LD_PRELOAD SafetyHook + CoreCLR host (when built)
  run_modded.sh                                       # Sets LD_PRELOAD="$DIR/libpae_linux.so" and execs the game
  _PlainAndEasyInjector_backup/
    global-metadata.dat                               # Original backup (created when Tier 1 metadata patching runs)
  <Game>_Data/il2cpp_data/Metadata/global-metadata.dat
  pae/
    load_order.txt                                    # Optional mod load order (one <ModName> per line; '#' comments)
    PlainAndEasyInjector.Il2Cpp.Runtime.dll
    PlainAndEasyInjector.Il2Cpp.Runtime.runtimeconfig.json
    PlainAndEasyInjector.dll
    pae_native.log                                    # Native SafetyHook + hostfxr boot log
    LogOutput.log                                     # Runtime & hook installation log
    ModOutput.log                                     # Managed mod PaeLog / ModLogger output
    mods/
      <ModName>/
        hooks.json                                    # Per-mod hook, startup, and Tier-2 slot guard manifest
        <ModName>.dll                                 # Mod assembly and non-shared dependencies
    stubs/
      Assembly-CSharp.dll ...
```

### Multi-Mod Support & Uninstalling

- `patcher.Install()` is **additive**: installing multiple mods stages each under `pae/mods/<ModName>/`, preserves existing mods, and keeps the original `_PlainAndEasyInjector_backup/global-metadata.dat` untouched. Reinstalling the same `<ModName>` replaces only that mod's folder, and `Patcher.UninstallMod(gameDir, "<ModName>")` removes a single mod.
- Override `<ModName>` via `Il2CppOptions.ModName` or `Il2CppLinuxOptions.ModName`, and control load order with an optional `pae/load_order.txt` (default alphabetical; one native detour per shared RVA with per-mod error isolation).

Launch the modded game via:

```bash
chmod +x ./run_modded.sh
./run_modded.sh
```

### Known Limitations

- **Native library build host:** Cross-compiling `native/pae-linux` from Windows without a Linux sysroot/toolchain is not bundled; build `libpae_linux.so` on Linux x64 (or WSL2) and place it next to the game executable or set `Il2CppLinuxOptions.NativeBuildDir` / `PAE_LINUX_NATIVE_DIR`.
- **Value-type instance hooks & AOT generics:** Hooking instance methods on structs is unsupported, and calling stripped/ungenerated AOT generic methods raises `ExecutionEngineException`.
- **In-place `Install()` metadata backup:** Tier-1 `SetStringInMethod` edits overwrite `global-metadata.dat` after backing up the untouched file to `_PlainAndEasyInjector_backup/global-metadata.dat`; restore that backup before re-patching with different Tier-1 literals.
