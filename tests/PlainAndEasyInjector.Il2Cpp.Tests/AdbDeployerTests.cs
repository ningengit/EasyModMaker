using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class AdbDeployerTests : IDisposable
{
    readonly string _apkPath;

    public AdbDeployerTests()
    {
        _apkPath = Path.Combine(Path.GetTempPath(), $"pae_adb_test_{Guid.NewGuid():N}.apk");
        File.WriteAllText(_apkPath, "dummy");
    }

    public void Dispose()
    {
        try { if (File.Exists(_apkPath)) File.Delete(_apkPath); } catch { }
    }

    [Fact]
    public void Deploy_NoMetadataPatch_RunsOnlyInstallReplace()
    {
        var calls = new List<(string Exe, string Args)>();
        AdbDeployer.Deploy(
            _apkPath,
            "com.example.game",
            metadataPatched: false,
            adbPath: "adb.exe",
            deviceSerial: "SER123",
            runCommand: (exe, args) =>
            {
                calls.Add((exe, args));
                return (0, "Success", "");
            });

        Assert.Single(calls);
        Assert.Equal("adb.exe", calls[0].Exe);
        Assert.Equal($"-s \"SER123\" install -r \"{_apkPath}\"", calls[0].Args);
    }

    [Fact]
    public void Deploy_WithMetadataPatch_RunsInstallReplaceThenPmClear()
    {
        var calls = new List<string>();
        AdbDeployer.Deploy(
            _apkPath,
            "com.example.game",
            metadataPatched: true,
            adbPath: "adb.exe",
            deviceSerial: null,
            runCommand: (_, args) =>
            {
                calls.Add(args);
                return (0, "Success", "");
            });

        Assert.Equal(2, calls.Count);
        Assert.Equal($"install -r \"{_apkPath}\"", calls[0]);
        Assert.Equal("shell pm clear com.example.game", calls[1]);
    }

    [Fact]
    public void Deploy_SignatureMismatch_UninstallsAndReinstallsCleanly()
    {
        var calls = new List<string>();
        AdbDeployer.Deploy(
            _apkPath,
            "com.example.game",
            metadataPatched: true,
            adbPath: "adb.exe",
            deviceSerial: "DEV1",
            runCommand: (_, args) =>
            {
                calls.Add(args);
                if (calls.Count == 1)
                    return (1, "", "adb: failed to install: Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: signatures do not match]");
                return (0, "Success", "");
            });

        Assert.Equal(3, calls.Count);
        Assert.Equal($"-s \"DEV1\" install -r \"{_apkPath}\"", calls[0]);
        Assert.Equal("-s \"DEV1\" uninstall com.example.game", calls[1]);
        Assert.Equal($"-s \"DEV1\" install \"{_apkPath}\"", calls[2]);
    }

    [Fact]
    public void Deploy_PmClearFailure_FallsBackToUninstallAndReinstall()
    {
        var calls = new List<string>();
        AdbDeployer.Deploy(
            _apkPath,
            "com.example.game",
            metadataPatched: true,
            adbPath: "adb.exe",
            deviceSerial: null,
            runCommand: (_, args) =>
            {
                calls.Add(args);
                if (args.StartsWith("shell pm clear", StringComparison.Ordinal))
                    return (1, "", "SecurityException");
                return (0, "Success", "");
            });

        Assert.Equal(4, calls.Count);
        Assert.Equal($"install -r \"{_apkPath}\"", calls[0]);
        Assert.Equal("shell pm clear com.example.game", calls[1]);
        Assert.Equal("uninstall com.example.game", calls[2]);
        Assert.Equal($"install \"{_apkPath}\"", calls[3]);
    }

    [Fact]
    public void Deploy_OtherInstallFailure_ThrowsInvalidOperationException()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            AdbDeployer.Deploy(
                _apkPath,
                "com.example.game",
                metadataPatched: false,
                adbPath: "adb.exe",
                deviceSerial: null,
                runCommand: (_, _) => (1, "", "Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]")));

        Assert.Contains("INSTALL_FAILED_INSUFFICIENT_STORAGE", ex.Message);
    }
}
