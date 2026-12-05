# Easy Mod Maker

Modular, game-agnostic C# Unity **Mono** and **IL2CPP** (Android ARM64, Windows x64, Linux x64) modding toolkit (MIT license).

Write one C# mod—hook methods, intercept/modify arguments, run startup code, and patch Unity textures, audio, or serialized fields—without dealing with Harmony boilerplate or manual IL2CPP interop.

## Quick Start

### 1. Code Hooking (`PlainAndEasyInjector`)

Hook any Unity game method with `AddBeforeRun`, `AddAfterRun`, or `RunAtGameStart`. The same API works across **Mono** and **IL2CPP** (Windows, Linux, and Android), and multiple independent mods can hook the same method cleanly.

```csharp
using PlainAndEasyInjector;

var patcher = Patcher.Open(@"C:\Path\To\Game"); // or a .apk / Linux game directory

// Run code once as soon as the game boots
patcher.RunAtGameStart(() =>
{
    PaeLog.Info("Hello from my mod!");
});

// Run BEFORE a method executes (return false to skip the original method)
patcher.Method<PlayerScript>(nameof(PlayerScript.Update))
    .AddBeforeRun((PlayerScript self) =>
    {
        // Inspect or modify state before Update() runs
        return true;
    });

// Run AFTER a method executes
patcher.Method<GameControllerScript>(nameof(GameControllerScript.Start))
    .AddAfterRun((GameControllerScript self) =>
    {
        PaeLog.Info("GameController started!");
    });

// Install additively into pae/mods/<ModName>/ (preserves other installed mods)
patcher.Install();
```

To remove a single mod without touching other installed mods or backups:

```csharp
Patcher.UninstallMod(@"C:\Path\To\Game", "MyModName");
```

### 2. Asset Patching (`AssetBundleModifier` & `AssetBundleModifier.Media`)

Replace textures, sprites, audio clips, or serialized `MonoBehaviour` fields offline with automatic backups:

```csharp
using AssetBundleModifier;
using AssetBundleModifier.Media;

var plan = new ModPlan();
plan.ReplaceTexture(MyGameAssets.TitleLogo, "assets/custom_logo.png");
plan.ReplaceAudio(MyGameAssets.MenuMusic, "assets/custom_theme.ogg");

var patcher = new AssetPatcher(@"C:\Path\To\Game_Data", backupStore);
patcher.Apply(plan);
```

### 3. Multi-Mod Support (IL2CPP)

On Windows, Linux, and Android IL2CPP, each mod installs into its own folder under `pae/mods/<ModName>/`. Multiple mods load in alphabetical order (or via an optional `pae/load_order.txt`), share a single native detour per target method, and chain their `Before` / `ModifyArgs` / `After` callbacks with per-mod error isolation.

---

## Projects

### Core & Mono
- **`src/AssetBundleModifier`** (`netstandard2.0`, NuGet `AssetBundleModifier`): Strongly-typed asset addressing and patching core (`AssetAddress`, `Handle<T>`, expression-based `FieldPath`, `ModPlan`, `AssetEditor<T>`, `AssetPatcher`, `IPatchOp`, `BackupStore`, `ClassDataResolver`) for Unity `.assets` files and AssetBundles.
- **`src/AssetBundleModifier.Media`** (`netstandard2.0`, NuGet `AssetBundleModifier.Media`): Texture/Sprite (PNG to Unity `Texture2D`/`Sprite`) and Audio (WAV/OGG to FSB5 `AudioClip`) patch operations for `AssetBundleModifier`.
- **`src/PlainAndEasyInjector`** (`net10.0;netstandard2.1`, NuGet `PlainAndEasyInjector`): Unified C# patching API and runtime hook/asset loader for Unity Mono (Mono.Cecil) and IL2CPP games (packs `ingame/netstandard2.1/PlainAndEasyInjector.dll` and `buildTransitive/PlainAndEasyInjector.targets`).
- **`src/AssetBundleModifier.Generator`** (`net10.0;net11.0`, local CLI tool, not packed): `sync-types` generator producing strongly-typed `Handle<T>` and `MonoBehaviour` address classes from a game's Unity data.

### IL2CPP (Android ARM64, Windows x64, Linux x64)
- **`src/PlainAndEasyInjector.Il2Cpp`** (`net11.0`, local tool/library): Clean-room IL2CPP backend for `PlainAndEasyInjector` supporting Android ARM64 (`arm64-v8a`), Windows x64 (`win-x64`), and Linux x64 (`linux-x64`) Unity IL2CPP games (single & split-APK merging, Windows/Linux `GameAssembly` locators, publicized stub generation, ARM64 + x86-64 string-literal scanners, `global-metadata.dat` patching, 16 KB aligned APK packaging/signing, `adb` deployment, Windows `version.dll` proxy staging, Linux `LD_PRELOAD` staging, and additive multi-mod staging). See [docs/ANDROID_IL2CPP.md](docs/ANDROID_IL2CPP.md), [docs/il2cpp-windows.md](docs/il2cpp-windows.md), and [docs/il2cpp-linux.md](docs/il2cpp-linux.md).
- **`src/PlainAndEasyInjector.Il2Cpp.Runtime`** (`net11.0`): In-game CoreCLR runtime host, multi-mod manifest discovery & hook chaining, `DynamicMethod` trampoline engine, `StringSlotGuard`, `Il2CppApi` wrapper, and `IMemberAccessBackend` for IL2CPP (Android ARM64, Windows x64, & Linux x64).
- **`native/pae-android`** (CMake / NDK r27+, MIT-licensed ShadowHook 2.x): Native `libmain.so` proxy + `libpae_native.so` CoreCLR bootstrapper (`arm64-v8a`, 16 KB ELF alignment).
- **`native/pae-win`** (CMake / MSVC x64, BSD-2-Clause MinHook 1.3.4): Native `version.dll` drop-in proxy + `hostfxr`/`nethost` CoreCLR bootstrapper (`win-x64`).
- **`native/pae-linux`** (CMake / GCC/Clang x64, BSL-1.0 SafetyHook 0.6.4 + MIT Zydis): Native `libpae_linux.so` `LD_PRELOAD` injector + `hostfxr`/`nethost` CoreCLR bootstrapper (`linux-x64`).

### Tests
- **`tests/AssetBundleModifier.Tests`** (`net472;net10.0;net11.0`): xUnit v3 test suite.
- **`tests/PlainAndEasyInjector.Il2Cpp.Tests`** (`net11.0`): xUnit v3 tests for the IL2CPP hook engine, multi-mod chaining/staging, metadata patcher, ARM64 & x86-64 literal scanners, Android/Windows/Linux locators, split-APK workspace, AXML parser, and `adb` deployer.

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

*(Building native bootstrappers requires: Android NDK r27+ & CMake 3.31+ for `native/pae-android`, MSVC x64 & CMake for `native/pae-win`, and GCC/Clang x64, CMake, & .NET 11 `nethost` for `native/pae-linux`.)*

## Class Data (`classdata.tpk`) Note

No Unity `classdata.tpk` type database or game binary is committed to this repository. Supply `--classdata <path>` or `ABM_CLASSDATA`, or (when supported by CLI commands) allow first-run HTTPS fetch from the upstream UABEA v8 release (`nesrak1/UABEA`, SHA-256 verified; note that upstream UABEA hosts the binary TPK data without an explicit separate data license).
