using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class LinuxIl2CppLocatorTests
{
    static string MakeTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pae-linux-loc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TryLocate_GameDirectory_FindsGameAssemblyMetadataAndExe()
    {
        string root = MakeTempDir();
        try
        {
            string gameAsm = Path.Combine(root, "GameAssembly.so");
            string exe = Path.Combine(root, "SampleGame.x86_64");
            string dataDir = Path.Combine(root, "SampleGame_Data");
            string metaDir = Path.Combine(dataDir, "il2cpp_data", "Metadata");
            Directory.CreateDirectory(metaDir);
            string meta = Path.Combine(metaDir, "global-metadata.dat");

            File.WriteAllBytes(gameAsm, [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            File.WriteAllBytes(exe, [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            File.WriteAllBytes(meta, [0xAF, 0x1B, 0xB1, 0xFA]);

            Assert.True(LinuxIl2CppLocator.CanOpen(root));
            Assert.True(LinuxIl2CppLocator.TryLocate(root, out var paths));
            Assert.NotNull(paths);
            Assert.Equal(Path.GetFullPath(root), paths.GameDir);
            Assert.Equal(gameAsm, paths.GameAssemblyPath);
            Assert.Equal(meta, paths.MetadataPath);
            Assert.Equal(dataDir, paths.GameDataDir);
            Assert.Equal(exe, paths.ExecutablePath);

            // Also accepts direct GameAssembly.so path
            Assert.True(LinuxIl2CppLocator.TryLocate(gameAsm, out var fromSo));
            Assert.NotNull(fromSo);
            Assert.Equal(paths.GameDir, fromSo.GameDir);
            Assert.Equal(paths.MetadataPath, fromSo.MetadataPath);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryLocate_RejectsMissingMetadataOrWindowsOrAndroidLayouts()
    {
        string root = MakeTempDir();
        try
        {
            File.WriteAllBytes(Path.Combine(root, "GameAssembly.so"), [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            Assert.False(LinuxIl2CppLocator.CanOpen(root));

            string androidMeta = Path.Combine(root, "assets", "bin", "Data", "Managed", "Metadata");
            Directory.CreateDirectory(androidMeta);
            File.WriteAllBytes(Path.Combine(androidMeta, "global-metadata.dat"), [0xAF, 0x1B, 0xB1, 0xFA]);
            Assert.False(LinuxIl2CppLocator.CanOpen(root));

            Assert.False(LinuxIl2CppLocator.CanOpen(Path.Combine(root, "app.apk")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
