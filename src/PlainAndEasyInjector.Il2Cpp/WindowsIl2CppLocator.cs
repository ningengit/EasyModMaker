using System.Diagnostics.CodeAnalysis;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Resolved file paths for a standalone Windows x64 IL2CPP Unity game directory.</summary>
public sealed record WindowsIl2CppPaths(
    string GameDir,
    string GameAssemblyPath,
    string MetadataPath,
    string GameDataDir,
    string? ExecutablePath);

/// <summary>Detects and locates standalone Windows IL2CPP game layouts (<c>GameAssembly.dll</c> + <c>*_Data\il2cpp_data\Metadata\global-metadata.dat</c>).</summary>
public static class WindowsIl2CppLocator
{
    public static bool CanOpen(string path) => TryLocate(path, out _);

    public static bool TryLocate(string path, [NotNullWhen(true)] out WindowsIl2CppPaths? paths)
    {
        paths = null;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }

        string gameDir;
        string gameAsm;
        if (File.Exists(full))
        {
            if (!Path.GetFileName(full).Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase))
                return false;
            gameAsm = full;
            gameDir = Path.GetDirectoryName(full) ?? "";
        }
        else if (Directory.Exists(full))
        {
            gameDir = full;
            gameAsm = Path.Combine(gameDir, "GameAssembly.dll");
            if (!File.Exists(gameAsm))
                return false;
        }
        else
        {
            return false;
        }

        if (string.IsNullOrEmpty(gameDir))
            return false;

        string? gameDataDir = null;
        string? metadataPath = null;
        foreach (string sub in Directory.GetDirectories(gameDir, "*_Data", SearchOption.TopDirectoryOnly))
        {
            string candidate = Path.Combine(sub, "il2cpp_data", "Metadata", "global-metadata.dat");
            if (File.Exists(candidate))
            {
                gameDataDir = sub;
                metadataPath = candidate;
                break;
            }
        }

        if (metadataPath is null)
        {
            string fallbackData = Path.Combine(gameDir, "Data");
            string candidate = Path.Combine(fallbackData, "il2cpp_data", "Metadata", "global-metadata.dat");
            if (File.Exists(candidate))
            {
                gameDataDir = fallbackData;
                metadataPath = candidate;
            }
        }

        if (metadataPath is null || gameDataDir is null)
            return false;

        string? exe = FindGameExecutable(gameDir, gameDataDir);
        paths = new WindowsIl2CppPaths(gameDir, gameAsm, metadataPath, gameDataDir, exe);
        return true;
    }

    static string? FindGameExecutable(string gameDir, string gameDataDir)
    {
        string dataName = Path.GetFileName(gameDataDir);
        if (dataName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
        {
            string expectedExe = Path.Combine(gameDir, dataName[..^5] + ".exe");
            if (File.Exists(expectedExe))
                return expectedExe;
        }

        return Directory.GetFiles(gameDir, "*.exe", SearchOption.TopDirectoryOnly)
            .FirstOrDefault(f => !Path.GetFileName(f).StartsWith("UnityCrashHandler", StringComparison.OrdinalIgnoreCase));
    }
}
