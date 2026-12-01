# Easy Mod Maker

Modular, game-agnostic C# Unity Mono modding toolkit (MIT license).

## Projects

- **`src/AssetBundleModifier`** (`netstandard2.0`, NuGet `AssetBundleModifier`): Strongly-typed asset addressing and patching core (`AssetAddress`, `Handle<T>`, expression-based `FieldPath`, `ModPlan`, `AssetEditor<T>`, `AssetPatcher`, `IPatchOp`, `BackupStore`, `ClassDataResolver`) for Unity `.assets` files and AssetBundles.
- **`src/AssetBundleModifier.Media`** (`netstandard2.0`, NuGet `AssetBundleModifier.Media`): Texture/Sprite (PNG to Unity `Texture2D`/`Sprite`) and Audio (WAV/OGG to FSB5 `AudioClip`) patch operations for `AssetBundleModifier`.
- **`src/PlainAndEasyInjector`** (`net10.0;netstandard2.1`, NuGet `PlainAndEasyInjector`): Offline Mono.Cecil IL code patcher and runtime hook/asset loader for Unity Mono games (packs `ingame/netstandard2.1/PlainAndEasyInjector.dll` and `buildTransitive/PlainAndEasyInjector.targets`).
- **`src/PlainAndEasyInjector.Il2Cpp`** (`net11.0`, local tool/library): Clean-room Android ARM64 (`arm64-v8a`) IL2CPP backend for `PlainAndEasyInjector` (single & split-APK merging, publicized stub generation, ARM64 string-literal scanner, `global-metadata.dat` patching, 16 KB aligned APK packaging/signing, and `adb` deployment). See [docs/ANDROID_IL2CPP.md](docs/ANDROID_IL2CPP.md).
- **`src/PlainAndEasyInjector.Il2Cpp.Runtime`** (`net11.0`): In-game CoreCLR runtime host, `DynamicMethod` trampoline engine, `Il2CppApi` wrapper, and `IMemberAccessBackend` for Android IL2CPP.
- **`native/pae-android`** (CMake / NDK r27+, MIT-licensed ShadowHook 2.x): Native `libmain.so` proxy + `libpae_native.so` CoreCLR bootstrapper (`arm64-v8a`, 16 KB ELF alignment).
- **`src/AssetBundleModifier.Generator`** (`net10.0;net11.0`, local CLI tool, not packed): `sync-types` generator producing strongly-typed `Handle<T>` and `MonoBehaviour` address classes from a game's Unity data.
- **`tests/AssetBundleModifier.Tests`** (`net472;net10.0;net11.0`): xUnit v3 test suite.
- **`tests/PlainAndEasyInjector.Il2Cpp.Tests`** (`net11.0`): xUnit v3 tests for the IL2CPP hook engine, metadata patcher, ARM64 literal scanner, split-APK workspace, AXML parser, and `adb` deployer.

## Building

No-game CI build (Debug only, using minimal local Unity API stubs that are never packed or shipped):

```powershell
dotnet build EasyModMaker.NoGame.slnf -c Debug
```

Real-game build (required for `Release` and `dotnet pack`):

```powershell
dotnet build EasyModMaker.slnx -c Release -p:GameManaged="C:\Path\To\Game_Data\Managed"
```

## Class Data (`classdata.tpk`) Note

No Unity `classdata.tpk` type database or game binary is committed to this repository. Supply `--classdata <path>` or `ABM_CLASSDATA`, or (when supported by CLI commands) allow first-run HTTPS fetch from the upstream UABEA v8 release (`nesrak1/UABEA`, SHA-256 verified; note that upstream UABEA hosts the binary TPK data without an explicit separate data license).
