# Easy Mod Maker

Modular, game-agnostic C# Unity **Mono** and **Android IL2CPP** modding toolkit (MIT license).

## Projects

### Core & Mono
- **`src/AssetBundleModifier`** (`netstandard2.0`, NuGet `AssetBundleModifier`): Strongly-typed asset addressing and patching core (`AssetAddress`, `Handle<T>`, expression-based `FieldPath`, `ModPlan`, `AssetEditor<T>`, `AssetPatcher`, `IPatchOp`, `BackupStore`, `ClassDataResolver`) for Unity `.assets` files and AssetBundles.
- **`src/AssetBundleModifier.Media`** (`netstandard2.0`, NuGet `AssetBundleModifier.Media`): Texture/Sprite (PNG to Unity `Texture2D`/`Sprite`) and Audio (WAV/OGG to FSB5 `AudioClip`) patch operations for `AssetBundleModifier`.
- **`src/PlainAndEasyInjector`** (`net10.0;netstandard2.1`, NuGet `PlainAndEasyInjector`): Unified C# patching API (`Patcher.Open`, `Method<T>`, `AddBeforeRun`, `AddAfterRun`, `ModifyArgs`, `SetStringInMethod`, `MemberAccess`, `RunAtGameStart`). Uses Mono.Cecil for Unity Mono games and delegates to `PlainAndEasyInjector.Il2Cpp` for Android IL2CPP targets.
- **`src/AssetBundleModifier.Generator`** (`net10.0;net11.0`, local CLI tool, not packed): `sync-types` generator producing strongly-typed `Handle<T>` and `MonoBehaviour` address classes from a game's Unity data.

### Android IL2CPP (Clean-Room MIT Stack)
- **`src/PlainAndEasyInjector.Il2Cpp`**: Offline Android IL2CPP backend, publicized stub generator (`gen-stubs`), ARM64 string-literal scanner, `global-metadata.dat` patcher, AXML split-flag cleaner, and 16 KB-aligned APK packager/signer (powered by `Il2CppStudio.Core`).
- **`src/PlainAndEasyInjector.Il2Cpp.Runtime`**: In-process `.NET 11` CoreCLR IL2CPP bridge, `DynamicMethod` reverse-P/Invoke hook engine (`AddBeforeRun`/`AddAfterRun`/`ModifyArgs`/ICF filtering), `StringSlotGuard` (method-scoped shared string overrides), and `MemberAccess` (`GetMember`/`SetMember`/`CallMethod`).
- **`native/pae-android`**: 16 KB-aligned ARM64 proxy `libmain.so` and CoreCLR bootstrapper (`libpae_native.so`) using **ShadowHook** (MIT) for native detouring — no DEX/smali edits and no LGPL dependencies.

### Tests
- **`tests/AssetBundleModifier.Tests`** (`net472;net10.0;net11.0`): xUnit v3 test suite for asset patching.
- **`tests/PlainAndEasyInjector.Il2Cpp.Tests`**: Unit tests for the IL2CPP hook engine, `global-metadata.dat` patcher, and ARM64 string-literal scanner.

## Android IL2CPP Quick Start

1. **Generate compile-time stubs** from an extracted APK directory so your mod project has IntelliSense for the game's types:
   ```powershell
   dotnet run --project src/PlainAndEasyInjector.Il2Cpp -- gen-stubs "C:\Path\To\Game\base" "C:\Path\To\Stubs"
   ```
2. **Write your mod using the same `PlainAndEasyInjector` API:**
   ```csharp
   using var patcher = Patcher.Open(@"C:\Path\To\Game\base");

   patcher.RunAtGameStart(() => PaeLog.Info("Mod loaded!"));
   patcher.Method<SomeGameClass>("SomeMethod")
          .AddBeforeRun((self, args) => { /* inspect or modify args */ })
          .SetStringInMethod("Old text", "New text");

   patcher.Save(@"C:\Path\To\Game_modded_signed.apk");
   ```
3. **Install & run** on an ARM64 Android device (`adb install`). If you patched `global-metadata.dat` over an existing install of the same `versionCode`, uninstall or run `adb shell pm clear <package>` so Unity doesn't reuse its cached metadata.

## Building

No-game CI build (Debug only, using minimal local Unity API stubs that are never packed or shipped):

```powershell
dotnet build EasyModMaker.NoGame.slnf -c Debug
```

Real-game build (required for `Release` and `dotnet pack`):

```powershell
dotnet build EasyModMaker.slnx -c Release -p:GameManaged="C:\Path\To\Game_Data\Managed"
```

Run IL2CPP unit tests:

```powershell
dotnet test tests/PlainAndEasyInjector.Il2Cpp.Tests
```

*(Building `native/pae-android` requires Android NDK r27+ and CMake 3.31+.)*

## Class Data (`classdata.tpk`) Note

No Unity `classdata.tpk` type database or game binary is committed to this repository. Supply `--classdata <path>` or `ABM_CLASSDATA`, or (when supported by CLI commands) allow first-run HTTPS fetch from the upstream UABEA v8 release (`nesrak1/UABEA`, SHA-256 verified; note that upstream UABEA hosts the binary TPK data without an explicit separate data license).
