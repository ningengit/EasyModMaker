using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Optional path and deployment overrides for Android IL2CPP packaging via <see cref="Patcher.Save"/> / <see cref="Patcher.Install"/>.</summary>
public static class Il2CppAndroidOptions
{
    public static string? NativeBuildDir { get; set; }
    public static string? ShadowHookSoPath { get; set; }
    public static string? CoreClrRuntimeDir { get; set; }
    public static string? RuntimeDllPath { get; set; }
    public static string? KeystorePath { get; set; }
    public static string? StubsDir { get; set; }
    public static string? AdbPath { get; set; }
    public static string? AdbDeviceSerial { get; set; }
    public static string? InstallApkPath { get; set; }
    public static string? ModName { get; set; }
}

internal sealed class Il2CppAndroidBackendFactory : IPatcherBackendFactory
{
    public bool CanOpen(string path) => ApkInputWorkspace.CanOpen(path);

    public IPatcherBackend Open(string path) => new Il2CppAndroidBackend(path);
}

internal sealed class Il2CppAndroidBackend : Il2CppBackendBase
{
    readonly ApkInputWorkspace _inputWorkspace;
    readonly string _originalInputPath;
    readonly string _inputDir;

    public Il2CppAndroidBackend(string inputPath)
        : this(ApkInputWorkspace.Open(inputPath))
    {
    }

    Il2CppAndroidBackend(ApkInputWorkspace inputWorkspace)
        : base(
            LoadWorkspace(inputWorkspace),
            Path.Combine(inputWorkspace.ExtractedDir, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat"),
            () => Il2CppAndroidOptions.StubsDir)
    {
        _inputWorkspace = inputWorkspace;
        _originalInputPath = inputWorkspace.OriginalPath;
        _inputDir = inputWorkspace.ExtractedDir;
    }

    static Il2CppWorkspace LoadWorkspace(ApkInputWorkspace inputWorkspace)
    {
        Il2CppWorkspace? ws = null;
        try
        {
            ws = Il2CppWorkspace.Load(inputWorkspace.ExtractedDir, new DiagnosticCollector());
            if (ws.AddressMap is null)
                throw new InvalidOperationException($"Failed to resolve IL2CPP AddressMap from '{inputWorkspace.OriginalPath}'.");
            return ws;
        }
        catch
        {
            ws?.Dispose();
            inputWorkspace.Dispose();
            throw;
        }
    }

    public override string? Save(string? outputDir, bool copyGameFiles)
    {
        string outApk = ResolveOutputApkPath(outputDir);
        string runtimeDll = ResolveRuntimeDllPath(Il2CppAndroidOptions.RuntimeDllPath, "PAE_ANDROID_RUNTIME_DLL");
        string paeLibDll = ResolvePlainAndEasyInjectorDll(runtimeDll);
        string nativeDir = ResolveNativeBuildDir();
        string shadowhook = ResolveShadowHookSoPath(nativeDir);
        string coreclrDir = ResolveCoreClrRuntimeDir();
        string keystore = Il2CppAndroidOptions.KeystorePath
            ?? Path.Combine(Path.GetDirectoryName(outApk)!, "debug.keystore");

        var (allModDlls, stubDlls, tempStubDir) = PrepareModsAndStubs();
        try
        {
            byte[]? patchedMetadataBytes = BuildPatchedMetadataBytes();

            var packOpts = new AndroidPackOptions(
                InputDirectory: _inputDir,
                OutputApkPath: outApk,
                NativeBuildDir: nativeDir,
                ShadowHookSoPath: shadowhook,
                CoreClrRuntimeDir: coreclrDir,
                RuntimeDllPath: runtimeDll,
                ModDllPaths: allModDlls,
                KeystorePath: keystore,
                Hooks: Array.Empty<HookSpec>(),
                PrebuiltManifest: Manifest,
                ExtraRuntimeDllPaths: new[] { paeLibDll },
                StubDllPaths: stubDlls,
                PatchedMetadataBytes: patchedMetadataBytes,
                ModName: ResolveModName(Il2CppAndroidOptions.ModName));

            AndroidApkPackager.Pack(packOpts);
            return outApk;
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

    public override bool Install()
    {
        string? apkPath = Save(Il2CppAndroidOptions.InstallApkPath, copyGameFiles: false);
        if (string.IsNullOrEmpty(apkPath))
            return false;

        string manifestPath = Path.Combine(_inputDir, "AndroidManifest.xml");
        string? packageName = File.Exists(manifestPath)
            ? AxmlManifestCleaner.TryReadPackageName(File.ReadAllBytes(manifestPath))
            : null;

        AdbDeployer.Deploy(
            apkPath,
            packageName,
            metadataPatched: HasMetadataPatches,
            adbPath: Il2CppAndroidOptions.AdbPath,
            deviceSerial: Il2CppAndroidOptions.AdbDeviceSerial);
        return true;
    }

    public override void Dispose()
    {
        base.Dispose();
        _inputWorkspace.Dispose();
    }

    string ResolveOutputApkPath(string? outputDir)
    {
        if (!string.IsNullOrWhiteSpace(outputDir) && outputDir.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(outputDir);

        string trimmed = _originalInputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(trimmed) ?? Environment.CurrentDirectory;
        string name = _inputWorkspace.InputKind == "apk"
            ? Path.GetFileNameWithoutExtension(trimmed)
            : Path.GetFileName(trimmed);
        string dir = string.IsNullOrWhiteSpace(outputDir) ? parent : Path.GetFullPath(outputDir);
        return Path.Combine(dir, $"{name}_patched.apk");
    }

    static string ResolveNativeBuildDir()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.NativeBuildDir))
            return Il2CppAndroidOptions.NativeBuildDir;
        if (Environment.GetEnvironmentVariable("PAE_ANDROID_NATIVE_DIR") is { Length: > 0 } env)
            return env;

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", "arm64-v8a");
        if (Directory.Exists(sibling)) return sibling;

        if (FindUpwards(Path.Combine("native", "pae-android", "build", "arm64-v8a"), isDir: true) is { } repoBuild)
            return repoBuild;

        throw new DirectoryNotFoundException("Could not locate arm64-v8a native build directory (set Il2CppAndroidOptions.NativeBuildDir or PAE_ANDROID_NATIVE_DIR).");
    }

    static string ResolveShadowHookSoPath(string nativeDir)
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.ShadowHookSoPath))
            return Il2CppAndroidOptions.ShadowHookSoPath;
        if (Environment.GetEnvironmentVariable("PAE_SHADOWHOOK_SO") is { Length: > 0 } env)
            return env;

        string nextToNative = Path.Combine(nativeDir, "libshadowhook.so");
        if (File.Exists(nextToNative)) return nextToNative;

        if (FindUpwards(Path.Combine("native", "pae-android", "third_party", "shadowhook", "lib", "arm64-v8a", "libshadowhook.so"), isDir: false) is { } repoSo)
            return repoSo;

        throw new FileNotFoundException("Could not locate libshadowhook.so (set Il2CppAndroidOptions.ShadowHookSoPath or PAE_SHADOWHOOK_SO).");
    }

    static string ResolveCoreClrRuntimeDir()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.CoreClrRuntimeDir))
            return Il2CppAndroidOptions.CoreClrRuntimeDir;
        if (Environment.GetEnvironmentVariable("PAE_ANDROID_CORECLR_DIR") is { Length: > 0 } env)
            return env;

        string nugetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages", "microsoft.netcore.app.runtime.android-arm64");
        if (Directory.Exists(nugetRoot))
        {
            string? best = Directory.GetDirectories(nugetRoot)
                .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
                .Select(d => Path.Combine(d, "runtimes", "android-arm64"))
                .FirstOrDefault(Directory.Exists);
            if (best != null) return best;
        }

        throw new DirectoryNotFoundException("Could not locate microsoft.netcore.app.runtime.android-arm64 NuGet package directory.");
    }
}
