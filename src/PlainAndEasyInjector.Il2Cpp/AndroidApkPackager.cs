using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Metadata;
using Il2CppStudio.Core.Workspace;
using PlainAndEasyInjector.Il2Cpp.Runtime;

namespace PlainAndEasyInjector.Il2Cpp;

public sealed record HookSpec(
    string Assembly,
    string Namespace,
    string TypeName,
    string MethodName,
    int ParamCount,
    string Kind,
    string HookAssembly,
    string HookType,
    string HookMethod);

public sealed record AndroidPackOptions(
    string InputDirectory,
    string OutputApkPath,
    string NativeBuildDir,
    string ShadowHookSoPath,
    string CoreClrRuntimeDir,
    string RuntimeDllPath,
    IReadOnlyList<string> ModDllPaths,
    string KeystorePath,
    IReadOnlyList<HookSpec> Hooks,
    HookManifest? PrebuiltManifest = null,
    IReadOnlyList<string>? ExtraRuntimeDllPaths = null,
    IReadOnlyList<string>? StubDllPaths = null,
    byte[]? PatchedMetadataBytes = null,
    string? ModName = null);

public static class AndroidApkPackager
{
    static readonly string[] CoreClrNativeLibraries =
    [
        "libcoreclr.so",
        "libclrjit.so",
        "libSystem.Native.so",
        "libSystem.Globalization.Native.so",
        "libSystem.IO.Compression.Native.so",
        "libSystem.Security.Cryptography.Native.Android.so",
    ];

    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Pack(AndroidPackOptions options)
    {
        if (!Directory.Exists(options.InputDirectory) && !File.Exists(options.InputDirectory))
            throw new FileNotFoundException($"Input APK or directory not found: {options.InputDirectory}", options.InputDirectory);
        if (!File.Exists(options.ShadowHookSoPath))
            throw new FileNotFoundException("ShadowHook library not found.", options.ShadowHookSoPath);
        if (!File.Exists(options.RuntimeDllPath))
            throw new FileNotFoundException("Runtime DLL not found.", options.RuntimeDllPath);

        string libMainSo = Path.Combine(options.NativeBuildDir, "libmain.so");
        string libPaeSo = Path.Combine(options.NativeBuildDir, "libpae_native.so");
        if (!File.Exists(libMainSo) || !File.Exists(libPaeSo))
            throw new FileNotFoundException($"Native libraries not found in {options.NativeBuildDir}.");

        using var inputWs = ApkInputWorkspace.Open(options.InputDirectory);
        string resolvedInputDir = inputWs.ExtractedDir;

        HookManifest manifest = options.PrebuiltManifest ?? ResolveHooksFromCli(resolvedInputDir, options.Hooks);

        string tempRoot = Path.Combine(Path.GetTempPath(), "pae-il2cpp-pack-" + Guid.NewGuid().ToString("N"));
        string stageDir = Path.Combine(tempRoot, "stage");
        Directory.CreateDirectory(stageDir);

        try
        {
            StageExtractedApk(resolvedInputDir, stageDir);
            if (options.PatchedMetadataBytes != null)
            {
                string metaRel = Path.Combine("assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat");
                string metaStagePath = Path.Combine(stageDir, metaRel);
                long oldLen = File.Exists(metaStagePath) ? new FileInfo(metaStagePath).Length : 0;
                Directory.CreateDirectory(Path.GetDirectoryName(metaStagePath)!);
                File.WriteAllBytes(metaStagePath, options.PatchedMetadataBytes);
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Wrote patched global-metadata.dat ({oldLen} -> {options.PatchedMetadataBytes.Length} bytes).");
            }
            CleanManifest(stageDir);
            InjectNativeLibraries(stageDir, libMainSo, libPaeSo, options.ShadowHookSoPath, options.CoreClrRuntimeDir);
            InjectManagedPayload(stageDir, manifest, options);

            string unsignedApk = Path.Combine(tempRoot, "unsigned.apk");
            string alignedApk = Path.Combine(tempRoot, "aligned.apk");
            CreateApkZip(stageDir, unsignedApk);

            string buildToolsDir = FindBuildToolsDir();
            string zipalign = Path.Combine(buildToolsDir, "zipalign.exe");
            string apksignerJar = Path.Combine(buildToolsDir, "lib", "apksigner.jar");
            string? modernJavaHome = FindModernJavaHome();
            string javaExe = modernJavaHome != null && File.Exists(Path.Combine(modernJavaHome, "bin", "java.exe"))
                ? Path.Combine(modernJavaHome, "bin", "java.exe")
                : "java";

            Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Running zipalign (16 KB page alignment) via {zipalign}...");
            RunTool(zipalign, $"-f -P 16 4 \"{unsignedApk}\" \"{alignedApk}\"", null);

            EnsureDebugKeystore(options.KeystorePath, modernJavaHome);

            string outApk = Path.GetFullPath(options.OutputApkPath);
            Directory.CreateDirectory(Path.GetDirectoryName(outApk)!);

            Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Signing APK via {apksignerJar}...");
            RunTool(javaExe,
                $"-jar \"{apksignerJar}\" sign --ks \"{options.KeystorePath}\" --ks-pass pass:android --key-pass pass:android --out \"{outApk}\" \"{alignedApk}\"",
                modernJavaHome);

            Console.WriteLine("[PlainAndEasyInjector.Il2Cpp] Verifying 16 KB alignment & APK signature...");
            RunTool(zipalign, $"-c -P 16 -v 4 \"{outApk}\"", null, quietStdout: true);
            RunTool(javaExe, $"-jar \"{apksignerJar}\" verify --verbose \"{outApk}\"", modernJavaHome);
            Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Packed signed APK: {outApk}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    static HookManifest ResolveHooksFromCli(string inputDir, IReadOnlyList<HookSpec> specs)
    {
        Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Loading IL2CPP metadata & binary from '{inputDir}'...");
        var sink = new DiagnosticCollector();
        using var ws = Il2CppWorkspace.Load(inputDir, sink);
        if (ws.AddressMap is null)
            throw new InvalidOperationException("Failed to resolve IL2CPP AddressMap (CodeRegistration/MetadataRegistration missing).");

        var manifest = new HookManifest();
        foreach (var spec in specs)
        {
            string wantedImg = spec.Assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? spec.Assembly
                : spec.Assembly + ".dll";
            string wantedFull = string.IsNullOrEmpty(spec.Namespace)
                ? spec.TypeName
                : $"{spec.Namespace}.{spec.TypeName}";

            TypeModel type = ws.Model.Types.FirstOrDefault(t =>
                string.Equals(t.ImageName, wantedImg, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(t.FullName, wantedFull, StringComparison.Ordinal) ||
                 string.Equals(t.Name, spec.TypeName, StringComparison.Ordinal) && string.Equals(t.Namespace, spec.Namespace, StringComparison.Ordinal)))
                ?? throw new InvalidOperationException($"Type '{wantedFull}' not found in '{wantedImg}'.");

            MethodModel method = type.Methods.FirstOrDefault(m =>
                string.Equals(m.Name, spec.MethodName, StringComparison.Ordinal) &&
                m.ParameterNames.Count == spec.ParamCount)
                ?? throw new InvalidOperationException($"Method '{type.FullName}.{spec.MethodName}' with {spec.ParamCount} param(s) not found.");

            ulong va = ws.AddressMap.GetMethodVa(method.Index);
            ulong rva = ws.AddressMap.GetMethodRva(method.Index);
            if (rva == 0)
                throw new InvalidOperationException($"Method '{type.FullName}.{method.Name}' has no native code RVA (stripped or abstract).");

            var candidates = ws.AddressMap.CandidatesAt(va);
            bool isFolded = candidates.Count > 1;
            if (isFolded)
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Warning: {type.FullName}.{method.Name} (RVA 0x{rva:X}) is ICF-folded with {candidates.Count - 1} other method(s); runtime MethodInfo filter enabled.");
            else
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Resolved {type.FullName}.{method.Name} -> RVA 0x{rva:X}, token=0x{method.Token:X8}, isStatic={method.IsStatic}");

            manifest.Hooks.Add(new HookEntry
            {
                Assembly = wantedImg,
                Namespace = type.Namespace,
                TypeName = type.Name,
                MethodName = method.Name,
                MethodToken = method.Token,
                ParamCount = spec.ParamCount,
                IsStatic = method.IsStatic,
                Rva = rva,
                IsFolded = isFolded,
                Kind = spec.Kind,
                ArgMode = "None",
                HasSelf = false,
                ReturnsValue = false,
                HookAssembly = spec.HookAssembly,
                HookType = spec.HookType,
                HookMethod = spec.HookMethod,
            });
        }
        return manifest;
    }

    static void StageExtractedApk(string inputDir, string stageDir)
    {
        Console.WriteLine("[PlainAndEasyInjector.Il2Cpp] Staging base APK contents...");
        foreach (string src in Directory.EnumerateFiles(inputDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(inputDir, src).Replace('\\', '/');
            if (ApkInputWorkspace.IsOldSignatureFile(rel))
                continue;

            string dst = Path.Combine(stageDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
        }
    }

    static void CleanManifest(string stageDir)
    {
        string manifestPath = Path.Combine(stageDir, "AndroidManifest.xml");
        byte[] raw = File.ReadAllBytes(manifestPath);
        byte[] cleaned = AxmlManifestCleaner.CleanSplitRequirements(raw);
        File.WriteAllBytes(manifestPath, cleaned);
        Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Cleaned AndroidManifest.xml split attributes ({raw.Length} -> {cleaned.Length} bytes).");
    }

    static void InjectNativeLibraries(
        string stageDir,
        string libMainSo,
        string libPaeSo,
        string shadowHookSo,
        string coreClrRuntimeDir)
    {
        string arm64Dir = Path.Combine(stageDir, "lib", "arm64-v8a");
        if (!Directory.Exists(arm64Dir))
            throw new DirectoryNotFoundException($"Expected ABI directory '{arm64Dir}' (only arm64-v8a is supported in Milestone 2).");

        string origMain = Path.Combine(arm64Dir, "libmain.so");
        string movedOrig = Path.Combine(arm64Dir, "libmain_orig.so");
        if (!File.Exists(movedOrig))
        {
            if (!File.Exists(origMain))
                throw new FileNotFoundException("Original libmain.so not found in APK.", origMain);
            File.Move(origMain, movedOrig, overwrite: true);
        }

        File.Copy(libMainSo, origMain, overwrite: true);
        File.Copy(libPaeSo, Path.Combine(arm64Dir, "libpae_native.so"), overwrite: true);
        File.Copy(shadowHookSo, Path.Combine(arm64Dir, "libshadowhook.so"), overwrite: true);

        string shadowHookNothing = Path.Combine(Path.GetDirectoryName(shadowHookSo)!, "libshadowhook_nothing.so");
        if (File.Exists(shadowHookNothing))
        {
            File.Copy(shadowHookNothing, Path.Combine(arm64Dir, "libshadowhook_nothing.so"), overwrite: true);
            Console.WriteLine("[PlainAndEasyInjector.Il2Cpp] Bundled libshadowhook_nothing.so.");
        }
        else
        {
            Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Warning: sibling libshadowhook_nothing.so not found next to {shadowHookSo}; ShadowHook 2.x requires it.");
        }

        string coreNativeDir = Path.Combine(coreClrRuntimeDir, "native");
        foreach (string lib in CoreClrNativeLibraries)
        {
            string src = Path.Combine(coreNativeDir, lib);
            if (!File.Exists(src))
                throw new FileNotFoundException($"Required CoreCLR native library missing: {src}");
            File.Copy(src, Path.Combine(arm64Dir, lib), overwrite: true);
        }
    }

    static void InjectManagedPayload(string stageDir, HookManifest manifest, AndroidPackOptions options)
    {
        string paeDir = Path.Combine(stageDir, "assets", "pae");
        string bclDir = Path.Combine(paeDir, "bcl");
        string modsDir = Path.Combine(paeDir, "mods");
        string stubsDir = Path.Combine(paeDir, "stubs");
        Directory.CreateDirectory(bclDir);
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(stubsDir);

        string? explicitModName = !string.IsNullOrWhiteSpace(options.ModName)
            ? Il2CppBackendBase.SanitizeModName(options.ModName)
            : options.ModDllPaths.Count > 0
                ? Il2CppBackendBase.SanitizeModName(Path.GetFileNameWithoutExtension(options.ModDllPaths[0]))
                : null;

        string hooksJsonPath;
        if (explicitModName != null)
        {
            string targetModDir = Path.Combine(modsDir, explicitModName);
            if (Directory.Exists(targetModDir))
                Directory.Delete(targetModDir, recursive: true);
            Directory.CreateDirectory(targetModDir);

            manifest.ModName = explicitModName;
            hooksJsonPath = Path.Combine(targetModDir, "hooks.json");
            File.WriteAllText(hooksJsonPath, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            foreach (string modDll in options.ModDllPaths)
            {
                if (!File.Exists(modDll))
                    throw new FileNotFoundException($"Mod assembly not found: {modDll}");
                File.Copy(modDll, Path.Combine(targetModDir, Path.GetFileName(modDll)), overwrite: true);
            }
        }
        else
        {
            hooksJsonPath = Path.Combine(paeDir, "hooks.json");
            File.WriteAllText(hooksJsonPath, JsonSerializer.Serialize(manifest, JsonOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            foreach (string modDll in options.ModDllPaths)
            {
                if (!File.Exists(modDll))
                    throw new FileNotFoundException($"Mod assembly not found: {modDll}");
                File.Copy(modDll, Path.Combine(modsDir, Path.GetFileName(modDll)), overwrite: true);
            }
        }

        string runtimeDest = Path.Combine(paeDir, Path.GetFileName(options.RuntimeDllPath));
        File.Copy(options.RuntimeDllPath, runtimeDest, overwrite: true);

        if (options.ExtraRuntimeDllPaths != null)
        {
            foreach (string extra in options.ExtraRuntimeDllPaths)
            {
                if (!File.Exists(extra))
                    throw new FileNotFoundException($"Extra runtime dependency not found: {extra}");
                File.Copy(extra, Path.Combine(paeDir, Path.GetFileName(extra)), overwrite: true);
            }
        }

        int stubCount = 0;
        if (options.StubDllPaths != null)
        {
            foreach (string stubDll in options.StubDllPaths)
            {
                if (!File.Exists(stubDll))
                    throw new FileNotFoundException($"Stub assembly not found: {stubDll}");
                File.Copy(stubDll, Path.Combine(stubsDir, Path.GetFileName(stubDll)), overwrite: true);
                stubCount++;
            }
        }

        string coreLibDir = Path.Combine(options.CoreClrRuntimeDir, "lib", "net11.0");
        if (!Directory.Exists(coreLibDir))
            throw new DirectoryNotFoundException($"CoreCLR BCL directory not found: {coreLibDir}");

        int bclCount = 0;
        foreach (string dll in Directory.EnumerateFiles(coreLibDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            File.Copy(dll, Path.Combine(bclDir, Path.GetFileName(dll)), overwrite: true);
            bclCount++;
        }

        var relFiles = Directory.EnumerateFiles(paeDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(paeDir, f).Replace('\\', '/'))
            .Where(r => !r.Equals("files.txt", StringComparison.OrdinalIgnoreCase) &&
                        !r.Equals("stamp.txt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToList();

        File.WriteAllText(Path.Combine(paeDir, "files.txt"), string.Join('\n', relFiles) + "\n", new UTF8Encoding(false));

        string stamp = ComputePayloadStamp(
            paeDir,
            relFiles,
            Path.Combine(options.NativeBuildDir, "libpae_native.so"));
        File.WriteAllText(Path.Combine(paeDir, "stamp.txt"), stamp, new UTF8Encoding(false));

        Console.WriteLine(
            $"[PlainAndEasyInjector.Il2Cpp] Staged assets/pae ({bclCount} BCL DLLs, {stubCount} stub DLLs, " +
            $"{options.ModDllPaths.Count} mod DLLs, {manifest.Hooks.Count} hooks, {manifest.StartupHooks.Count} startup hooks, stamp={stamp[..12]}...).");
    }

    static string ComputePayloadStamp(
        string paeDir,
        IReadOnlyList<string> relFiles,
        string nativeSo)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void Feed(IncrementalHash h, string label, string path)
        {
            h.AppendData(Encoding.UTF8.GetBytes(label));
            h.AppendData(File.ReadAllBytes(path));
        }

        Feed(sha, Path.GetFileName(nativeSo), nativeSo);
        foreach (string rel in relFiles)
        {
            if (rel.StartsWith("bcl/", StringComparison.OrdinalIgnoreCase))
                continue;
            string full = Path.Combine(paeDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full))
                Feed(sha, rel, full);
        }
        sha.AppendData(Encoding.UTF8.GetBytes($"count={relFiles.Count}"));
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    static void CreateApkZip(string stageDir, string zipPath)
    {
        Console.WriteLine("[PlainAndEasyInjector.Il2Cpp] Writing unsigned APK archive...");
        if (File.Exists(zipPath)) File.Delete(zipPath);

        using var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var files = Directory.EnumerateFiles(stageDir, "*", SearchOption.AllDirectories)
            .OrderBy(f => Path.GetRelativePath(stageDir, f).Replace('\\', '/'), StringComparer.Ordinal);

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(stageDir, file).Replace('\\', '/');
            bool storeUncompressed =
                rel.EndsWith(".so", StringComparison.OrdinalIgnoreCase) ||
                rel.Equals("resources.arsc", StringComparison.OrdinalIgnoreCase);

            var entry = zip.CreateEntry(rel, storeUncompressed ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
            using var entryStream = entry.Open();
            using var srcStream = File.OpenRead(file);
            srcStream.CopyTo(entryStream);
        }
    }

    static string FindBuildToolsDir()
    {
        string? sdk = Environment.GetEnvironmentVariable("ANDROID_HOME");
        if (string.IsNullOrWhiteSpace(sdk) || !Directory.Exists(sdk))
            sdk = Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT");
        if (string.IsNullOrWhiteSpace(sdk) || !Directory.Exists(sdk))
            sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk");

        string btRoot = Path.Combine(sdk, "build-tools");
        if (!Directory.Exists(btRoot))
            throw new DirectoryNotFoundException($"Android SDK build-tools not found under '{btRoot}'.");

        var best = Directory.GetDirectories(btRoot)
            .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0), Comparer<Version>.Default)
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "zipalign.exe")) && File.Exists(Path.Combine(d, "lib", "apksigner.jar")));

        return best ?? throw new DirectoryNotFoundException($"No build-tools directory containing zipalign.exe and lib/apksigner.jar found in '{btRoot}'.");
    }

    static string? FindModernJavaHome()
    {
        var candidates = new List<string>();
        foreach (string parent in new[] { @"C:\Program Files\Eclipse Adoptium", @"C:\Program Files\Java", @"C:\Program Files\Microsoft" })
        {
            if (Directory.Exists(parent))
                candidates.AddRange(Directory.GetDirectories(parent));
        }
        if (Environment.GetEnvironmentVariable("JAVA_HOME") is { Length: > 0 } current)
            candidates.Add(current);

        foreach (string dir in candidates.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
        {
            string javaExe = Path.Combine(dir, "bin", "java.exe");
            string releaseFile = Path.Combine(dir, "release");
            if (!File.Exists(javaExe) || !File.Exists(releaseFile)) continue;
            string text = File.ReadAllText(releaseFile);
            if (text.Contains("JAVA_VERSION=\"17") || text.Contains("JAVA_VERSION=\"21") || text.Contains("JAVA_VERSION=\"25") || text.Contains("JAVA_VERSION=\"2"))
                return dir;
        }
        return Environment.GetEnvironmentVariable("JAVA_HOME");
    }

    static void EnsureDebugKeystore(string keystorePath, string? javaHome)
    {
        if (File.Exists(keystorePath)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keystorePath))!);
        string keytool = javaHome != null && File.Exists(Path.Combine(javaHome, "bin", "keytool.exe"))
            ? Path.Combine(javaHome, "bin", "keytool.exe")
            : "keytool";
        Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Creating debug keystore at '{keystorePath}'...");
        RunTool(keytool,
            $"-genkeypair -v -keystore \"{keystorePath}\" -storepass android -alias androiddebugkey -keypass android " +
            "-keyalg RSA -keysize 2048 -validity 10000 -dname \"CN=Android Debug,O=Android,C=US\"",
            javaHome);
    }

    static void RunTool(string exePath, string args, string? javaHome, bool quietStdout = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (!string.IsNullOrEmpty(javaHome))
            psi.Environment["JAVA_HOME"] = javaHome;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (!quietStdout && !string.IsNullOrWhiteSpace(stdout))
            Console.WriteLine(stdout.TrimEnd());
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Tool '{Path.GetFileName(exePath)}' failed (exit {proc.ExitCode}):\n{stderr}\n{stdout}");
    }
}
