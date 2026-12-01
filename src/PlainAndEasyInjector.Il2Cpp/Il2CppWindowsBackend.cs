using System.Text.Json;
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

        var (allModDlls, stubDlls, tempStubDir) = PrepareModsAndStubs();
        try
        {
            byte[]? patchedMetadataBytes = BuildPatchedMetadataBytes();

            string paeDir = Path.Combine(targetDir, "pae");
            if (Directory.Exists(paeDir))
                Directory.Delete(paeDir, recursive: true);
            Directory.CreateDirectory(paeDir);
            string modsDir = Path.Combine(paeDir, "mods");
            string stubsDir = Path.Combine(paeDir, "stubs");
            Directory.CreateDirectory(modsDir);
            Directory.CreateDirectory(stubsDir);

            // 1. Drop-in proxy DLL alongside the game executable / UnityPlayer.dll
            File.Copy(proxyDll, Path.Combine(targetDir, "version.dll"), overwrite: true);

            // 2. Managed runtime + runtimeconfig + PlainAndEasyInjector
            CopyFileAndOptionalPdb(runtimeDll, paeDir);
            CopyFileAndOptionalPdb(paeLibDll, paeDir);
            WriteRuntimeConfig(Path.Combine(paeDir, "PlainAndEasyInjector.Il2Cpp.Runtime.runtimeconfig.json"));

            // 3. Mod DLLs + generated stub assemblies
            foreach (string modDll in allModDlls)
                CopyFileAndOptionalPdb(modDll, modsDir);
            foreach (string stubDll in stubDlls)
                File.Copy(stubDll, Path.Combine(stubsDir, Path.GetFileName(stubDll)), overwrite: true);

            // 4. hooks.json manifest
            var jsonOpts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(Path.Combine(paeDir, "hooks.json"), JsonSerializer.Serialize(Manifest, jsonOpts));

            // 5. Tier 1 patched global-metadata.dat (backing up untouched original on in-place Install)
            if (patchedMetadataBytes != null)
            {
                string relMeta = Path.GetRelativePath(_paths.GameDir, _paths.MetadataPath);
                string targetMeta = Path.Combine(targetDir, relMeta);
                Directory.CreateDirectory(Path.GetDirectoryName(targetMeta)!);

                if (backupMetadataInPlace)
                {
                    ReleaseWorkspace();
                    string backupDir = Path.Combine(_paths.GameDir, "_PlainAndEasyInjector_backup");
                    string backupMeta = Path.Combine(backupDir, "global-metadata.dat");
                    if (!File.Exists(backupMeta) && File.Exists(_paths.MetadataPath))
                    {
                        Directory.CreateDirectory(backupDir);
                        File.Copy(_paths.MetadataPath, backupMeta, overwrite: false);
                    }
                }

                File.WriteAllBytes(targetMeta, patchedMetadataBytes);
            }

            Console.WriteLine(
                $"[PlainAndEasyInjector] Staged Windows IL2CPP mod into '{targetDir}' " +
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

    static void CopyFileAndOptionalPdb(string dllPath, string destDir)
    {
        string fileName = Path.GetFileName(dllPath);
        File.Copy(dllPath, Path.Combine(destDir, fileName), overwrite: true);
        string pdb = Path.ChangeExtension(dllPath, ".pdb");
        if (File.Exists(pdb))
            File.Copy(pdb, Path.Combine(destDir, Path.GetFileName(pdb)), overwrite: true);
    }

    static void WriteRuntimeConfig(string path)
    {
        var config = new
        {
            runtimeOptions = new
            {
                tfm = "net11.0",
                framework = new
                {
                    name = "Microsoft.NETCore.App",
                    version = Il2CppWindowsOptions.DotNetRuntimeVersion,
                },
                rollForward = "LatestMinor",
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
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

    static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (string sub in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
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
