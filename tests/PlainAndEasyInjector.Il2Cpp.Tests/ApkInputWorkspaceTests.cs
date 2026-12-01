using System.IO.Compression;
using System.Text;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class ApkInputWorkspaceTests : IDisposable
{
    readonly string _root;

    public ApkInputWorkspaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "pae-ws-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Open_ExtractedDirectory_ReusesDirectoryWithoutOwning()
    {
        string dir = Path.Combine(_root, "extracted");
        CreateFile(Path.Combine(dir, "lib", "arm64-v8a", "libil2cpp.so"), "so");
        CreateFile(Path.Combine(dir, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat"), "meta");

        Assert.True(ApkInputWorkspace.CanOpen(dir));
        using var ws = ApkInputWorkspace.Open(dir);
        Assert.Equal("directory", ws.InputKind);
        Assert.False(ws.OwnsDirectory);
        Assert.Equal(Path.GetFullPath(dir), ws.ExtractedDir);
    }

    [Fact]
    public void Open_SingleApk_ExtractsWithoutOldSignaturesAndCleansUpOnDispose()
    {
        string apk = Path.Combine(_root, "game.apk");
        BuildZip(apk, new Dictionary<string, string>
        {
            ["AndroidManifest.xml"] = "MANIFEST",
            ["lib/arm64-v8a/libil2cpp.so"] = "IL2CPP",
            ["assets/bin/Data/Managed/Metadata/global-metadata.dat"] = "META",
            ["META-INF/MANIFEST.MF"] = "SIG1",
            ["META-INF/CERT.SF"] = "SIG2",
            ["META-INF/CERT.RSA"] = "SIG3",
            ["stamp-cert-sha256"] = "STAMP",
        });

        Assert.True(ApkInputWorkspace.CanOpen(apk));
        string extractedDir;
        using (var ws = ApkInputWorkspace.Open(apk))
        {
            extractedDir = ws.ExtractedDir;
            Assert.Equal("apk", ws.InputKind);
            Assert.True(ws.OwnsDirectory);
            Assert.True(File.Exists(Path.Combine(extractedDir, "lib", "arm64-v8a", "libil2cpp.so")));
            Assert.True(File.Exists(Path.Combine(extractedDir, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat")));
            Assert.False(File.Exists(Path.Combine(extractedDir, "META-INF", "CERT.SF")));
            Assert.False(File.Exists(Path.Combine(extractedDir, "stamp-cert-sha256")));
        }

        Assert.False(Directory.Exists(extractedDir));
    }

    [Fact]
    public void Open_SplitApkFolder_MergesBaseAndArm64AndCompanionSplitsPreservingBaseManifest()
    {
        string folder = Path.Combine(_root, "splits");
        Directory.CreateDirectory(folder);

        BuildZip(Path.Combine(folder, "base.apk"), new Dictionary<string, string>
        {
            ["AndroidManifest.xml"] = "BASE_MANIFEST",
            ["resources.arsc"] = "BASE_RES",
            ["assets/bin/Data/Managed/Metadata/global-metadata.dat"] = "META",
            ["META-INF/ANDROID.RSA"] = "OLDSIG",
        });

        BuildZip(Path.Combine(folder, "split_config.arm64_v8a.apk"), new Dictionary<string, string>
        {
            ["AndroidManifest.xml"] = "SPLIT_MANIFEST_SHOULD_NOT_WIN",
            ["resources.arsc"] = "SPLIT_RES_SHOULD_NOT_WIN",
            ["lib/arm64-v8a/libil2cpp.so"] = "ARM64_SO",
            ["META-INF/ANDROID.SF"] = "OLDSIG2",
        });

        BuildZip(Path.Combine(folder, "split_config.xxhdpi.apk"), new Dictionary<string, string>
        {
            ["AndroidManifest.xml"] = "DPI_MANIFEST_SHOULD_NOT_WIN",
            ["res/drawable-xxhdpi/icon.png"] = "ICON_DATA",
        });

        BuildZip(Path.Combine(folder, "split_config.armeabi_v7a.apk"), new Dictionary<string, string>
        {
            ["lib/armeabi-v7a/libil2cpp.so"] = "ARM32_SO_IGNORED",
        });

        Assert.True(ApkInputWorkspace.CanOpen(folder));
        string extractedDir;
        using (var ws = ApkInputWorkspace.Open(folder))
        {
            extractedDir = ws.ExtractedDir;
            Assert.Equal("split-apk-folder", ws.InputKind);
            Assert.True(ws.OwnsDirectory);

            Assert.Equal("BASE_MANIFEST", File.ReadAllText(Path.Combine(extractedDir, "AndroidManifest.xml")));
            Assert.Equal("BASE_RES", File.ReadAllText(Path.Combine(extractedDir, "resources.arsc")));
            Assert.Equal("ARM64_SO", File.ReadAllText(Path.Combine(extractedDir, "lib", "arm64-v8a", "libil2cpp.so")));
            Assert.Equal("ICON_DATA", File.ReadAllText(Path.Combine(extractedDir, "res", "drawable-xxhdpi", "icon.png")));
            Assert.False(File.Exists(Path.Combine(extractedDir, "lib", "armeabi-v7a", "libil2cpp.so")));
            Assert.False(File.Exists(Path.Combine(extractedDir, "META-INF", "ANDROID.RSA")));
            Assert.False(File.Exists(Path.Combine(extractedDir, "META-INF", "ANDROID.SF")));
        }

        Assert.False(Directory.Exists(extractedDir));
    }

    [Fact]
    public void Open_AlreadyPatchedApk_ThrowsAndCleansUpTempDir()
    {
        string apk = Path.Combine(_root, "already_patched.apk");
        BuildZip(apk, new Dictionary<string, string>
        {
            ["AndroidManifest.xml"] = "MANIFEST",
            ["lib/arm64-v8a/libil2cpp.so"] = "IL2CPP",
            ["lib/arm64-v8a/libmain_orig.so"] = "ORIG_MAIN",
            ["assets/bin/Data/Managed/Metadata/global-metadata.dat"] = "META",
        });

        var ex = Assert.Throws<InvalidOperationException>(() => ApkInputWorkspace.Open(apk));
        Assert.Contains("already patched", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    static void CreateFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    static void BuildZip(string zipPath, Dictionary<string, string> entries)
    {
        using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (rel, content) in entries)
        {
            var e = zip.CreateEntry(rel);
            using var s = e.Open();
            byte[] bytes = Encoding.UTF8.GetBytes(content);
            s.Write(bytes);
        }
    }
}
