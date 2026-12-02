using System.Text;
using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Optional path and runtime overrides for Linux x64 IL2CPP deployment via <see cref="Patcher.Save"/> / <see cref="Patcher.Install"/>.</summary>
public static class Il2CppLinuxOptions
{
    public static string? NativeBuildDir { get; set; }
    public static string? RuntimeDllPath { get; set; }
    public static string? StubsDir { get; set; }
    public static string DotNetRuntimeVersion { get; set; } = "11.0.0";
    public static bool RequireNativeLibrary { get; set; }
    public static string? ModName { get; set; }
}

internal sealed class Il2CppLinuxBackendFactory : IPatcherBackendFactory
{
    public bool CanOpen(string path) => LinuxIl2CppLocator.CanOpen(path);

    public IPatcherBackend Open(string path) => new Il2CppLinuxBackend(path);
}

internal sealed class Il2CppLinuxBackend : Il2CppBackendBase
{
    readonly LinuxIl2CppPaths _paths;

    public Il2CppLinuxBackend(string inputPath)
        : this(LocateRequired(inputPath))
    {
    }

    Il2CppLinuxBackend(LinuxIl2CppPaths paths)
        : base(
            LoadWorkspace(paths),
            paths.MetadataPath,
            () => Il2CppLinuxOptions.StubsDir)
    {
        _paths = paths;
    }

    static LinuxIl2CppPaths LocateRequired(string inputPath)
    {
        if (!LinuxIl2CppLocator.TryLocate(inputPath, out var paths))
            throw new DirectoryNotFoundException($"Could not locate a Linux IL2CPP game layout at '{inputPath}'.");
        return paths;
    }

    static Il2CppWorkspace LoadWorkspace(LinuxIl2CppPaths paths)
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
        string runtimeDll = ResolveRuntimeDllPath(Il2CppLinuxOptions.RuntimeDllPath, "PAE_LINUX_RUNTIME_DLL");
        string paeLibDll = ResolvePlainAndEasyInjectorDll(runtimeDll);
        string? nativeSo = TryResolveNativeSoPath();
        string modName = ResolveModName(Il2CppLinuxOptions.ModName);

        var (allModDlls, stubDlls, tempStubDir) = PrepareModsAndStubs();
        try
        {
            byte[]? patchedMetadataBytes = BuildPatchedMetadataBytes();

            // 1. Optional prebuilt native LD_PRELOAD library
            if (nativeSo != null)
            {
                File.Copy(nativeSo, Path.Combine(targetDir, "libpae_linux.so"), overwrite: true);
            }
            else if (Il2CppLinuxOptions.RequireNativeLibrary)
            {
                throw new FileNotFoundException(
                    "Could not locate libpae_linux.so (set Il2CppLinuxOptions.NativeBuildDir or PAE_LINUX_NATIVE_DIR).");
            }
            else
            {
                Console.WriteLine(
                    "[PlainAndEasyInjector] Warning: libpae_linux.so not found; skipping copy. " +
                    "Build native/pae-linux on Linux x64 (cmake -S native/pae-linux -B native/pae-linux/build/x64 -DCMAKE_BUILD_TYPE=Release && cmake --build native/pae-linux/build/x64) and place libpae_linux.so next to the game executable.");
            }

            // 2. Additive per-mod staging under pae/mods/<ModName>/ + runtime + stubs + metadata backup
            StageDesktopPayload(
                targetDir: targetDir,
                sourceGameDir: _paths.GameDir,
                sourceMetadataPath: _paths.MetadataPath,
                runtimeDll: runtimeDll,
                paeLibDll: paeLibDll,
                dotNetRuntimeVersion: Il2CppLinuxOptions.DotNetRuntimeVersion,
                modName: modName,
                manifest: Manifest,
                allModDlls: allModDlls,
                stubDlls: stubDlls,
                patchedMetadataBytes: patchedMetadataBytes,
                backupMetadataInPlace: backupMetadataInPlace,
                beforeMetadataWrite: backupMetadataInPlace ? ReleaseWorkspace : null);

            // 3. Launch helper script using LD_PRELOAD
            WriteLaunchScript(Path.Combine(targetDir, "run_modded.sh"), _paths.ExecutablePath);

            Console.WriteLine(
                $"[PlainAndEasyInjector] Staged Linux IL2CPP mod '{modName}' into '{targetDir}' " +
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

    static void WriteLaunchScript(string scriptPath, string? executablePath)
    {
        string exeName = string.IsNullOrEmpty(executablePath)
            ? "Game.x86_64"
            : Path.GetFileName(executablePath);

        string script =
            "#!/usr/bin/env bash\n" +
            "set -euo pipefail\n" +
            "DIR=\"$(cd \"$(dirname \"${BASH_SOURCE[0]}\")\" && pwd)\"\n" +
            "if [ -z \"${DOTNET_ROOT:-}\" ] && [ -d \"$HOME/.dotnet\" ]; then\n" +
            "  export DOTNET_ROOT=\"$HOME/.dotnet\"\n" +
            "fi\n" +
            "export LD_PRELOAD=\"$DIR/libpae_linux.so${LD_PRELOAD:+:$LD_PRELOAD}\"\n" +
            $"exec \"$DIR/{exeName}\" \"$@\"\n";

        File.WriteAllText(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    scriptPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                // Best effort chmod +x on POSIX hosts.
            }
        }
    }

    static void CopyGameTree(string sourceDir, string destDir)
    {
        foreach (string dir in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("pae", StringComparison.Ordinal) ||
                name.Equals("pae_patched", StringComparison.Ordinal) ||
                name.Equals("_PlainAndEasyInjector_backup", StringComparison.Ordinal))
            {
                continue;
            }
            CopyDirectoryRecursive(dir, Path.Combine(destDir, name));
        }

        foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("libpae_linux.so", StringComparison.Ordinal) ||
                name.Equals("run_modded.sh", StringComparison.Ordinal))
            {
                continue;
            }
            File.Copy(file, Path.Combine(destDir, name), overwrite: true);
        }
    }

    static string? TryResolveNativeSoPath()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppLinuxOptions.NativeBuildDir))
        {
            string explicitSo = Path.Combine(Il2CppLinuxOptions.NativeBuildDir, "libpae_linux.so");
            return File.Exists(explicitSo) ? explicitSo : null;
        }
        if (Environment.GetEnvironmentVariable("PAE_LINUX_NATIVE_DIR") is { Length: > 0 } env)
        {
            string envSo = Path.Combine(env, "libpae_linux.so");
            return File.Exists(envSo) ? envSo : null;
        }

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", "linux-x64", "libpae_linux.so");
        if (File.Exists(sibling)) return sibling;

        if (FindUpwards(Path.Combine("native", "pae-linux", "build", "x64", "libpae_linux.so"), isDir: false) is { } repoSo)
            return repoSo;

        return null;
    }
}
