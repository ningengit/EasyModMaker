# Android IL2CPP Modding (`PlainAndEasyInjector.Il2Cpp`)

Experimental clean-room code modding support for offline Android ARM64 (`arm64-v8a`) Unity IL2CPP games, preserving the same `PlainAndEasyInjector` C# API used on Mono (`Patcher.Open`, `Method<T>`, `AddBeforeRun`, `AddAfterRun`, `ModifyArgs`, `SetStringInMethod`, `MemberAccess`, `RunAtGameStart`, `Save`, `Install`).

## Architecture

- **Clean-room permissive stack:** No LGPL dependencies (`Il2CppInterop` is not used). Native hooking uses MIT-licensed **ShadowHook 2.x**, metadata/binary lifting uses `Il2CppStudio.Core`, and managed code runs inside **.NET CoreCLR** (`android-arm64`) hosted in-process via a proxy `libmain.so` -> `libpae_native.so`.
- **Two-project split:**
  - `src/PlainAndEasyInjector.Il2Cpp`: Offline analyzer, publicized stub generator, ARM64 string-literal scanner, `global-metadata.dat` patcher, 16 KB page-aligned APK packager/signer, and `adb` deployer.
  - `src/PlainAndEasyInjector.Il2Cpp.Runtime`: In-game CoreCLR bootstrapper (`PaeIl2CppBootstrap`), `DynamicMethod` Cdecl trampoline generator (`Il2CppHookEngine`), `Il2CppApi` P/Invoke wrapper, `IMemberAccessBackend`, and `StringSlotGuard`.

---

## Prerequisites

1. **.NET 11 SDK** and the `Microsoft.NETCore.App.Runtime.android-arm64` runtime pack (restored automatically in local NuGet cache or pointed to via `Il2CppAndroidOptions.CoreClrRuntimeDir` / `PAE_ANDROID_CORECLR_DIR`).
2. **Android SDK** (`ANDROID_HOME` or `ANDROID_SDK_ROOT`) with:
   - `build-tools` (`zipalign`, `apksigner.jar`)
   - `platform-tools` (`adb`, needed for `Patcher.Install()`)
3. **JDK 17+** (`JAVA_HOME` or standard Adoptium/Microsoft/Oracle install) for `apksigner` and debug `keytool`.
4. **Android NDK r27+** (only needed when rebuilding `native/pae-android`, e.g., via `native/pae-android/CMakeLists.txt` with 16 KB ELF page alignment and ShadowHook).

---

## 1. Generate Publicized Game Stubs

Point `PlainAndEasyInjector.Il2Cpp gen-stubs` at any extracted APK folder, standalone `.apk`, or split-APK folder (`base.apk` + `split_config.arm64_v8a.apk`):

```powershell
dotnet run --project src\PlainAndEasyInjector.Il2Cpp -- gen-stubs `
  --input C:\path\to\game-apks `
  --output C:\path\to\stubs
```

Reference `C:\path\to\stubs\*.dll` (`<Private>false</Private>`) alongside `PlainAndEasyInjector` and `PlainAndEasyInjector.Il2Cpp` in your mod project.

---

## 2. Write & Build / Deploy Your Mod

Use the standard `PlainAndEasyInjector` API—`Patcher.Open(...)` accepts:
- a standalone `.apk` file,
- a split-APK folder (`base.apk` + `split_config.arm64_v8a.apk` + companion splits), or
- an already-extracted APK directory.

```csharp
using System.Runtime.CompilerServices;
using PlainAndEasyInjector;
using PlainAndEasyInjector.Il2Cpp;
using PlainAndEasyInjector.Logging;

// Set Il2CppAndroidOptions.StubsDir before JITing methods that reference stub types
Il2CppAndroidOptions.StubsDir = @"C:\path\to\stubs";

using var patcher = Patcher.Open(@"C:\path\to\game-apks");
ApplyMod(patcher);

// Option A: write a 16 KB aligned, signed standalone APK
string? signedApk = patcher.Save(@"C:\path\to\MyGame_modded.apk");

// Option B: pack, sign, deploy over adb, and clear stale metadata cache if needed
// patcher.Install();

[MethodImpl(MethodImplOptions.NoInlining)]
static void ApplyMod(Patcher patcher)
{
    var log = new ModLogger("MyMod");
    patcher.RunAtGameStart(() => log.Info("Mod initialized!"), "MyModInit");

    patcher.Method<EnemyController>("TakeDamage")
           .AddBeforeRun<int>((enemy, dmg) =>
           {
               int hp = enemy.GetMember<int>("health");
               log.Info($"Enemy taking {dmg} dmg (hp={hp})");
               return false; // run original
           });

    patcher.SetStringInMethod<TitleScreen>("Start", "Play", "Play (Modded)");
}
```

### `SetStringInMethod` Behavior (Tier 1 vs Tier 2)

- **Tier 1 (unique string literal):** If the string literal index in `global-metadata.dat` is referenced exclusively by the target method (including its async/iterator state machines and lambdas), `PlainAndEasyInjector.Il2Cpp` appends the new UTF-8 string to `global-metadata.dat` and updates `StringLiterals[idx]` + header section offsets.
- **Tier 2 (shared string literal):** If other methods also reference the same `global-metadata.dat` literal index, `Il2CppAndroidBackend` automatically installs a method-scoped runtime `StringSlotGuard` hook on the target method that swaps `*slotVa` to a GC-rooted `il2cpp_string_new_utf16` instance on entry and restores it in a `finally` block on exit—leaving all other callers untouched.

### `Patcher.Install()` & Multi-Mod Support

`patcher.Install()` packs & signs the merged standalone APK, detects the package name from `AndroidManifest.xml`, runs `adb install -r` (automatically falling back to `adb uninstall <pkg>` + `adb install` on `INSTALL_FAILED_UPDATE_INCOMPATIBLE`), and runs `adb shell pm clear <pkg>` whenever `global-metadata.dat` was patched so Unity does not read stale cached metadata from private app storage.

- **Per-mod layout:** Each mod is staged under `assets/pae/mods/<ModName>/` (`hooks.json` + mod `.dll`s), preserving any existing mod folders when re-packing an already-modded APK (and preserving `libmain_orig.so`). Legacy single `assets/pae/hooks.json` payloads remain supported as a fallback.
- **Load order & chaining:** Mods load in alphabetical order (or via optional `assets/pae/load_order.txt`), sharing one ShadowHook detour per target RVA with chained handlers and per-mod error isolation. Override `<ModName>` via `Il2CppOptions.ModName` or `Il2CppAndroidOptions.ModName`, and remove a single mod from an extracted directory via `Patcher.UninstallMod(extractedDir, "<ModName>")`.

Override `adb` / device target if needed via `Il2CppAndroidOptions.AdbPath`, `Il2CppAndroidOptions.AdbDeviceSerial` (`PAE_ADB_SERIAL` / `ANDROID_SERIAL`), and `Il2CppAndroidOptions.InstallApkPath`.

---

## Known Limitations

- **ABI:** Currently targets `arm64-v8a` only.
- **Offline / non-tamper-protected APKs:** Apps guarded by Play Integrity, signature pinning, or encrypted `global-metadata.dat` are out of scope.
- **Implemented APIs:** `Method<T>` / `Method(...)`, `AddBeforeRun`, `AddAfterRun`, `ModifyArgs`, `Dictionary<string, Argument>`, `MemberAccess` (`GetMember`/`SetMember`/`CallMethod`), `RunAtGameStart`, and `SetStringInMethod` (`Occurrence.All`/`First`/`Last`/`Specific`) are implemented.
- **Deferred to later milestones:** `SetIntInMethod` / `SetFloatInMethod` / numeric & bool literal edits, `AddMod<TMod>`, instance hooks on value types (`struct`), and Android AssetBundle patching via `AssetBundleModifier`.
- **Manual `adb install -r` note:** If you install a Tier 1 (`global-metadata.dat`) mod manually with `adb install -r` instead of `patcher.Install()`, clear app data (`adb shell pm clear <package>`) or uninstall first if Unity cached metadata from an earlier install of the same `versionCode`.
