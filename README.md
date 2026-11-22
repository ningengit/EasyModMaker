# Easy Mod Maker

Modular, game-agnostic C# Unity Mono modding toolkit (MIT license).

## Projects

- **`src/AssetBundleModifier`** (`netstandard2.0`): Strongly-typed asset addressing (`AssetAddress`, `Handle<T>`, expression-based `FieldPath`, `ModPlan`, `AssetEditor<T>`, `IPatchOp`, `BackupStore`).
- **`src/PlainAndEasyInjector`** (`net10.0;netstandard2.1`): Offline Mono.Cecil IL code patcher and runtime hook/asset loader for Unity Mono games.
- **`tests/AssetBundleModifier.Tests`** (`net472;net10.0;net11.0`): xUnit v3 test suite.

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
