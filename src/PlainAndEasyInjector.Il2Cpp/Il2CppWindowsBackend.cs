using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Optional path and runtime overrides for Windows x64 IL2CPP deployment via <see cref="Patcher.Save"/> / <see cref="Patcher.Install"/>.</summary>
public static class Il2CppWindowsOptions
{
    public static string? NativeBuildDir { get; set; }
    public static string? RuntimeDllPath { get; set; }
    public static string? StubsDir { get; set; }
    public static string DotNetRuntimeVersion { get; set; } = "11.0.0";
    public static string? ModName { get; set; }
}

internal sealed class Il2CppWindowsBackendFactory : IPatcherBackendFactory
{
    public bool CanOpen(string path) => WindowsIl2CppLocator.CanOpen(path);

    public IPatcherBackend Open(string path) => new Il2CppWindowsBackend(path);
}

internal sealed class Il2CppWindowsBackend : Il2CppBackendBase
{
    readonly WindowsIl2CppPaths _paths;

    public Il2CppWindowsBackend(string inputPath)
        : this(LocateRequired(inputPath))
    {
    }

    Il2CppWindowsBackend(WindowsIl2CppPaths paths)
        : base(
            LoadWorkspace(paths),
            paths.MetadataPath,
            () => Il2CppWindowsOptions.StubsDir)
    {
        _paths = paths;
    }

    static WindowsIl2CppPaths LocateRequired(string inputPath)
    {
        if (!WindowsIl2CppLocator.TryLocate(inputPath, out var paths))
            throw new DirectoryNotFoundException($"Could not locate a Windows IL2CPP game layout at '{inputPath}'.");
        return paths;
    }

    static Il2CppWorkspace LoadWorkspace(WindowsIl2CppPaths paths)
    {
        Il2CppWorkspace? ws = null;
        try
        {
            ws = Il2CppWorkspace.Load(paths.GameDir, new DiagnosticCollector());
            if (ws.AddressMap is null)
                throw new InvalidOperationException($"Failed to resolve IL2CPP AddressMap from '{paths.GameAssemblyPath}'.");
            return ws;
        }
        catch
        {
            ws?.Dispose();
            throw;
        }
    }

    public override string? Save(string? outputDir, bool copyGameFiles)
    {
        string targetDir = string.IsNullOrWhiteSpace(outputDir)
            ? Path.Combine(_paths.GameDir, "pae_patched")
            : Path.GetFullPath(outputDir);

        Directory.CreateDirectory(targetDir);
        if (copyGameFiles)
            CopyGameTree(_paths.GameDir, targetDir);

        StageIntoDirectory(targetDir, backupMetadataInPlace: false);
        return targetDir;
    }

    public override bool Install()
    {
        StageIntoDirectory(_paths.GameDir, backupMetadataInPlace: true);
        return true;
    }

    void StageIntoDirectory(string targetDir, bool backupMetadataInPlace)
    {
        string runtimeDll = ResolveRuntimeDllPath(Il2CppWindowsOptions.RuntimeDllPath, "PAE_WIN_RUNTIME_DLL");
        string paeLibDll = ResolvePlainAndEasyInjectorDll(runtimeDll);
        string proxyDll = Path.Combine(ResolveNativeBuildDir(), "version.dll");
        if (!File.Exists(proxyDll))
            throw new FileNotFoundException($"Could not locate native Windows proxy DLL at '{proxyDll}'.", proxyDll);

        string modName = ResolveModName(Il2CppWindowsOptions.ModName);
        var (allModDlls, stubDlls, tempStubDir) = PrepareModsAndStubs();
        try
        {
            byte[]? patchedMetadataBytes = BuildPatchedMetadataBytes();

            // 1. Drop-in proxy DLL alongside the game executable / UnityPlayer.dll
            File.Copy(proxyDll, Path.Combine(targetDir, "version.dll"), overwrite: true);

            // 2. Additive per-mod staging under pae/mods/<ModName>/ + runtime + stubs + metadata backup
            StageDesktopPayload(
                targetDir: targetDir,
                sourceGameDir: _paths.GameDir,
                sourceMetadataPath: _paths.MetadataPath,
                runtimeDll: runtimeDll,
                paeLibDll: paeLibDll,
                dotNetRuntimeVersion: Il2CppWindowsOptions.DotNetRuntimeVersion,
                modName: modName,
                manifest: Manifest,
                allModDlls: allModDlls,
                stubDlls: stubDlls,
                patchedMetadataBytes: patchedMetadataBytes,
                backupMetadataInPlace: backupMetadataInPlace,
                beforeMetadataWrite: backupMetadataInPlace ? ReleaseWorkspace : null);

            Console.WriteLine(
                $"[PlainAndEasyInjector] Staged Windows IL2CPP mod '{modName}' into '{targetDir}' " +
                $"({Manifest.Hooks.Count} hook(s), {Manifest.StartupHooks.Count} startup(s), {Manifest.StringSlotOverrides.Count} Tier-2 slot guard(s)" +
                (patchedMetadataBytes != null ? ", Tier-1 metadata patched" : "") + ").");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempStubDir))
                    Directory.Delete(tempStubDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    static void CopyGameTree(string sourceDir, string destDir)
    {
        foreach (string dir in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("pae", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("pae_patched", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("_PlainAndEasyInjector_backup", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            CopyDirectoryRecursive(dir, Path.Combine(destDir, name));
        }

        foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("version.dll", StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
    }

    static string ResolveNativeBuildDir()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppWindowsOptions.NativeBuildDir))
            return Il2CppWindowsOptions.NativeBuildDir;
        if (Environment.GetEnvironmentVariable("PAE_WIN_NATIVE_DIR") is { Length: > 0 } env)
            return env;

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", "win-x64");
        if (Directory.Exists(sibling)) return sibling;

        if (FindUpwards(Path.Combine("native", "pae-win", "build", "x64"), isDir: true) is { } repoBuild)
            return repoBuild;

        throw new DirectoryNotFoundException("Could not locate Windows x64 native build directory (set Il2CppWindowsOptions.NativeBuildDir or PAE_WIN_NATIVE_DIR).");
    }
}
