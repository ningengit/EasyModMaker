using System.Diagnostics;

namespace PlainAndEasyInjector.Il2Cpp;

internal static class AdbDeployer
{
    public static string FindAdbPath(string? explicitAdbPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitAdbPath))
        {
            if (File.Exists(explicitAdbPath))
                return Path.GetFullPath(explicitAdbPath);
            throw new FileNotFoundException($"Configured adb executable not found: '{explicitAdbPath}'.", explicitAdbPath);
        }

        if (Environment.GetEnvironmentVariable("PAE_ADB_PATH") is { Length: > 0 } envAdb && File.Exists(envAdb))
            return Path.GetFullPath(envAdb);

        foreach (string? root in new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
        })
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            string exeName = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
            string candidate = Path.Combine(root, "platform-tools", exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return OperatingSystem.IsWindows() ? "adb.exe" : "adb";
    }

    public static void Deploy(
        string apkPath,
        string? packageName,
        bool metadataPatched,
        string? adbPath = null,
        string? deviceSerial = null,
        Func<string, string, (int ExitCode, string StdOut, string StdErr)>? runCommand = null)
    {
        if (!File.Exists(apkPath))
            throw new FileNotFoundException($"Signed APK not found: '{apkPath}'.", apkPath);

        string adb = adbPath ?? FindAdbPath(null);
        string? serial = !string.IsNullOrWhiteSpace(deviceSerial)
            ? deviceSerial.Trim()
            : Environment.GetEnvironmentVariable("PAE_ADB_SERIAL") ?? Environment.GetEnvironmentVariable("ANDROID_SERIAL");
        string prefix = !string.IsNullOrWhiteSpace(serial) ? $"-s \"{serial.Trim()}\" " : "";

        var exec = runCommand ?? ExecuteProcess;

        Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Deploying '{apkPath}' via {adb}...");
        var installRes = exec(adb, $"{prefix}install -r \"{apkPath}\"");
        string combined = installRes.StdOut + "\n" + installRes.StdErr;

        if (installRes.ExitCode != 0)
        {
            if (combined.Contains("INSTALL_FAILED_UPDATE_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(packageName))
            {
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Signature mismatch on '{packageName}'; uninstalling existing package and reinstalling cleanly...");
                var uninst = exec(adb, $"{prefix}uninstall {packageName}");
                if (uninst.ExitCode != 0)
                    throw new InvalidOperationException($"adb uninstall {packageName} failed (exit {uninst.ExitCode}): {uninst.StdOut}\n{uninst.StdErr}".Trim());

                var cleanInstall = exec(adb, $"{prefix}install \"{apkPath}\"");
                if (cleanInstall.ExitCode != 0)
                    throw new InvalidOperationException($"adb install failed after uninstall (exit {cleanInstall.ExitCode}): {cleanInstall.StdOut}\n{cleanInstall.StdErr}".Trim());

                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Installed '{packageName}' cleanly.");
                return;
            }

            throw new InvalidOperationException($"adb install -r failed (exit {installRes.ExitCode}): {combined.Trim()}");
        }

        Console.WriteLine("[PlainAndEasyInjector.Il2Cpp] APK installed.");

        if (metadataPatched && !string.IsNullOrWhiteSpace(packageName))
        {
            // Unity caches extracted global-metadata.dat in app private data across in-place updates.
            Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] global-metadata.dat was patched; clearing cached app data for '{packageName}'...");
            var pmClear = exec(adb, $"{prefix}shell pm clear {packageName}");
            if (pmClear.ExitCode != 0)
            {
                Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Warning: 'pm clear {packageName}' failed; falling back to clean uninstall + install...");
                var uninst = exec(adb, $"{prefix}uninstall {packageName}");
                if (uninst.ExitCode != 0)
                    throw new InvalidOperationException($"adb uninstall {packageName} failed (exit {uninst.ExitCode}): {uninst.StdOut}\n{uninst.StdErr}".Trim());

                var cleanInstall = exec(adb, $"{prefix}install \"{apkPath}\"");
                if (cleanInstall.ExitCode != 0)
                    throw new InvalidOperationException($"adb install failed after pm clear fallback (exit {cleanInstall.ExitCode}): {cleanInstall.StdOut}\n{cleanInstall.StdErr}".Trim());
            }
        }
    }

    static (int ExitCode, string StdOut, string StdErr) ExecuteProcess(string exePath, string args)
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
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exePath}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, stdout, stderr);
    }
}
