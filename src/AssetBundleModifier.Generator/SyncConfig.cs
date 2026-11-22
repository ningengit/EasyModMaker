using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetBundleModifier.Generator;

public sealed class SyncConfig
{
    public string GameName { get; set; } = "Game";
    public string Namespace { get; set; } = "GameMod.GameAssets";
    public string OutputDirectory { get; set; } = "games/Game.GameApi";
    public string FrameworkVersion { get; set; } = "0.1.0-dev";
    public List<string> IncludeClasses { get; set; } = new() { "MonoBehaviour", "RectTransform", "Texture2D", "AudioClip" };
    public List<string> PublicizeAssemblies { get; set; } = new() { "Assembly-CSharp" };
    public List<string> Files { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true
    };

    public static SyncConfig Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Config path cannot be empty.", nameof(path));

        string full = Path.GetFullPath(path);
        if (!File.Exists(full))
            throw new FileNotFoundException($"sync-types config not found: {full}", full);

        string json = File.ReadAllText(full);
        SyncConfig? cfg = JsonSerializer.Deserialize<SyncConfig>(json, JsonOptions);
        if (cfg == null)
            throw new InvalidOperationException($"Failed to deserialize sync-types config: {full}");

        return cfg;
    }

    public string ResolveOutputDirectory(string configFilePath)
    {
        if (Path.IsPathRooted(OutputDirectory))
            return Path.GetFullPath(OutputDirectory);

        string configDir = Path.GetDirectoryName(Path.GetFullPath(configFilePath)) ?? Directory.GetCurrentDirectory();
        return Path.GetFullPath(Path.Combine(configDir, OutputDirectory));
    }
}
