using System.IO.Compression;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>
/// Resolves an Android IL2CPP input target (extracted directory, single <c>.apk</c>, or split-APK folder)
/// into a merged directory containing <c>lib/arm64-v8a/libil2cpp.so</c> and <c>global-metadata.dat</c>.
/// </summary>
public sealed class ApkInputWorkspace : IDisposable
{
    const string Il2CppRel = "lib/arm64-v8a/libil2cpp.so";
    const string MetadataRel = "assets/bin/Data/Managed/Metadata/global-metadata.dat";
    const string MainOrigRel = "lib/arm64-v8a/libmain_orig.so";

    public string OriginalPath { get; }
    public string ExtractedDir { get; }
    public bool OwnsDirectory { get; }
    public string InputKind { get; }

    ApkInputWorkspace(string originalPath, string extractedDir, bool ownsDirectory, string inputKind)
    {
        OriginalPath = originalPath;
        ExtractedDir = extractedDir;
        OwnsDirectory = ownsDirectory;
        InputKind = inputKind;
    }

    public static bool CanOpen(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        if (Directory.Exists(path))
        {
            if (IsExtractedDirectory(path))
                return true;
            return FindSplitBundle(path) != null;
        }

        if (File.Exists(path) && path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return IsStandaloneApk(path);

        return false;
    }

    public static ApkInputWorkspace Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Input path must not be empty.", nameof(path));

        string full = Path.GetFullPath(path);

        if (Directory.Exists(full))
        {
            if (IsExtractedDirectory(full))
            {
                RejectIfAlreadyPatched(full, ownsDir: false);
                return new ApkInputWorkspace(full, full, ownsDirectory: false, inputKind: "directory");
            }

            if (FindSplitBundle(full) is { } bundle)
            {
                string tempDir = CreateTempExtractDir();
                try
                {
                    Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Merging split APK folder '{full}' (base={Path.GetFileName(bundle.BaseApk)}, splits={bundle.SplitApks.Count})...");
                    ExtractApkEntries(bundle.BaseApk, tempDir, overwriteProtectedBaseFiles: true);
                    foreach (string splitApk in bundle.SplitApks)
                        ExtractApkEntries(splitApk, tempDir, overwriteProtectedBaseFiles: false);

                    EnsureRequiredPayloadPresent(tempDir, full);
                    RejectIfAlreadyPatched(tempDir, ownsDir: true);
                    return new ApkInputWorkspace(full, tempDir, ownsDirectory: true, inputKind: "split-apk-folder");
                }
                catch
                {
                    TryDeleteDirectory(tempDir);
                    throw;
                }
            }

            throw new InvalidOperationException(
                $"Directory '{full}' is neither an extracted arm64-v8a IL2CPP APK nor a split-APK folder containing base + arm64_v8a APKs.");
        }

        if (File.Exists(full) && full.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            if (!IsStandaloneApk(full))
            {
                throw new InvalidOperationException(
                    $"APK '{full}' does not contain both '{Il2CppRel}' and '{MetadataRel}'. " +
                    "If this is a split APK bundle, pass the folder containing base.apk and split_config.arm64_v8a.apk.");
            }

            string tempDir = CreateTempExtractDir();
            try
            {
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Extracting standalone APK '{full}'...");
                ExtractApkEntries(full, tempDir, overwriteProtectedBaseFiles: true);
                EnsureRequiredPayloadPresent(tempDir, full);
                RejectIfAlreadyPatched(tempDir, ownsDir: true);
                return new ApkInputWorkspace(full, tempDir, ownsDirectory: true, inputKind: "apk");
            }
            catch
            {
                TryDeleteDirectory(tempDir);
                throw;
            }
        }

        throw new FileNotFoundException($"APK file or extracted IL2CPP directory not found: '{full}'.", full);
    }

    public void Dispose()
    {
        if (OwnsDirectory)
            TryDeleteDirectory(ExtractedDir);
    }

    internal static bool IsOldSignatureFile(string rel)
    {
        if (rel.Equals("stamp-cert-sha256", StringComparison.OrdinalIgnoreCase))
            return true;
        if (!rel.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
            return false;
        string name = rel.Substring("META-INF/".Length);
        if (name.Contains('/'))
            return false;
        return name.Equals("MANIFEST.MF", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".SF", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".RSA", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".DSA", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".EC", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsExtractedDirectory(string dir)
        => File.Exists(Path.Combine(dir, Il2CppRel.Replace('/', Path.DirectorySeparatorChar))) &&
           File.Exists(Path.Combine(dir, MetadataRel.Replace('/', Path.DirectorySeparatorChar)));

    static bool IsStandaloneApk(string apkPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(apkPath);
            return HasZipEntry(zip, Il2CppRel) && HasZipEntry(zip, MetadataRel);
        }
        catch
        {
            return false;
        }
    }

    sealed record SplitBundleInfo(string BaseApk, List<string> SplitApks);

    static SplitBundleInfo? FindSplitBundle(string folder)
    {
        string[] topApks = Directory.GetFiles(folder, "*.apk", SearchOption.TopDirectoryOnly)
            .Where(f => !Path.GetFileName(f).EndsWith("_patched.apk", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (topApks.Length == 0)
            return null;

        string? baseApk = topApks.FirstOrDefault(f =>
            Path.GetFileName(f).Equals("base.apk", StringComparison.OrdinalIgnoreCase) &&
            IsValidBaseApk(f));

        baseApk ??= topApks.FirstOrDefault(f =>
        {
            string name = Path.GetFileName(f);
            return !name.StartsWith("split_config.", StringComparison.OrdinalIgnoreCase) &&
                   !name.StartsWith("config.", StringComparison.OrdinalIgnoreCase) &&
                   IsValidBaseApk(f);
        });

        if (baseApk == null)
            return null;

        bool baseHasArm64 = ApkHasEntry(baseApk, Il2CppRel);
        var splits = new List<string>();
        bool foundArm64Split = false;

        foreach (string apk in topApks)
        {
            if (string.Equals(apk, baseApk, StringComparison.OrdinalIgnoreCase))
                continue;

            string name = Path.GetFileName(apk);
            if (IsForeignAbiSplitName(name))
                continue;

            bool hasArm64 = ApkHasEntry(apk, Il2CppRel);
            if (hasArm64)
            {
                foundArm64Split = true;
                splits.Add(apk);
                continue;
            }

            if ((name.StartsWith("split_config.", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("config.", StringComparison.OrdinalIgnoreCase)) &&
                !ApkHasEntry(apk, MetadataRel))
            {
                splits.Add(apk);
            }
        }

        if (!baseHasArm64 && !foundArm64Split)
            return null;

        return new SplitBundleInfo(baseApk, splits);
    }

    static bool IsValidBaseApk(string apkPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(apkPath);
            return HasZipEntry(zip, "AndroidManifest.xml") && HasZipEntry(zip, MetadataRel);
        }
        catch
        {
            return false;
        }
    }

    static bool ApkHasEntry(string apkPath, string entryName)
    {
        try
        {
            using var zip = ZipFile.OpenRead(apkPath);
            return HasZipEntry(zip, entryName);
        }
        catch
        {
            return false;
        }
    }

    static bool HasZipEntry(ZipArchive zip, string relPath)
    {
        foreach (var e in zip.Entries)
        {
            if (string.Equals(e.FullName.Replace('\\', '/'), relPath, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool IsForeignAbiSplitName(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        return lower.Contains("armeabi") ||
               lower.Contains("x86_64") ||
               lower.Contains("x86");
    }

    static void ExtractApkEntries(string apkPath, string destDir, bool overwriteProtectedBaseFiles)
    {
        string fullDestRoot = Path.GetFullPath(destDir);
        if (!fullDestRoot.EndsWith(Path.DirectorySeparatorChar))
            fullDestRoot += Path.DirectorySeparatorChar;

        using var zip = ZipFile.OpenRead(apkPath);
        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue;

            string rel = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(rel) || IsOldSignatureFile(rel))
                continue;

            if (!overwriteProtectedBaseFiles &&
                (rel.Equals("AndroidManifest.xml", StringComparison.OrdinalIgnoreCase) ||
                 rel.Equals("resources.arsc", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string targetPath = Path.GetFullPath(Path.Combine(fullDestRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Refusing zip entry outside target directory: '{entry.FullName}'.");

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var src = entry.Open();
            using var dst = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
            src.CopyTo(dst);
        }
    }

    static void EnsureRequiredPayloadPresent(string extractedDir, string originalInput)
    {
        if (!IsExtractedDirectory(extractedDir))
        {
            throw new InvalidOperationException(
                $"Merged input '{originalInput}' is missing required '{Il2CppRel}' or '{MetadataRel}'.");
        }
    }

    static void RejectIfAlreadyPatched(string extractedDir, bool ownsDir)
    {
        string marker = Path.Combine(extractedDir, MainOrigRel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(marker))
        {
            if (ownsDir)
                TryDeleteDirectory(extractedDir);
            throw new InvalidOperationException(
                $"'{extractedDir}' was already patched by PlainAndEasyInjector. Open the original unpatched APK or split-APK folder instead.");
        }
    }

    static string CreateTempExtractDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pae-il2cpp-in-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
