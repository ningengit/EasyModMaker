using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class WindowsIl2CppLocatorTests
{
    static string MakeTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pae-win-loc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TryLocate_GameDirectory_FindsGameAssemblyMetadataAndExe()
    {
        string root = MakeTempDir();
        try
        {
            string gameAsm = Path.Combine(root, "GameAssembly.dll");
            string exe = Path.Combine(root, "SampleGame.exe");
            string crashHandler = Path.Combine(root, "UnityCrashHandler64.exe");
            string dataDir = Path.Combine(root, "SampleGame_Data");
            string metaDir = Path.Combine(dataDir, "il2cpp_data", "Metadata");
            Directory.CreateDirectory(metaDir);
            string meta = Path.Combine(metaDir, "global-metadata.dat");

            File.WriteAllBytes(gameAsm, [0x4D, 0x5A]);
            File.WriteAllBytes(exe, [0x4D, 0x5A]);
            File.WriteAllBytes(crashHandler, [0x4D, 0x5A]);
            File.WriteAllBytes(meta, [0xAF, 0x1B, 0xB1, 0xFA]);

            Assert.True(WindowsIl2CppLocator.CanOpen(root));
            Assert.True(WindowsIl2CppLocator.TryLocate(root, out var paths));
            Assert.NotNull(paths);
            Assert.Equal(Path.GetFullPath(root), paths.GameDir);
            Assert.Equal(gameAsm, paths.GameAssemblyPath);
            Assert.Equal(meta, paths.MetadataPath);
            Assert.Equal(dataDir, paths.GameDataDir);
            Assert.Equal(exe, paths.ExecutablePath);

            // Also accepts direct GameAssembly.dll path
            Assert.True(WindowsIl2CppLocator.TryLocate(gameAsm, out var fromDll));
            Assert.NotNull(fromDll);
            Assert.Equal(paths.GameDir, fromDll.GameDir);
            Assert.Equal(paths.MetadataPath, fromDll.MetadataPath);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryLocate_RejectsMissingMetadataOrAndroidLayout()
    {
        string root = MakeTempDir();
        try
        {
            File.WriteAllBytes(Path.Combine(root, "GameAssembly.dll"), [0x4D, 0x5A]);
            Assert.False(WindowsIl2CppLocator.CanOpen(root));

            string androidMeta = Path.Combine(root, "assets", "bin", "Data", "Managed", "Metadata");
            Directory.CreateDirectory(androidMeta);
            File.WriteAllBytes(Path.Combine(androidMeta, "global-metadata.dat"), [0xAF, 0x1B, 0xB1, 0xFA]);
            Assert.False(WindowsIl2CppLocator.CanOpen(root));

            Assert.False(WindowsIl2CppLocator.CanOpen(Path.Combine(root, "app.apk")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
