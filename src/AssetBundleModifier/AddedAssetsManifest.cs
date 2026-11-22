using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetBundleModifier;

public sealed class AddedAssetRecord
{
    public string Name { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string File { get; set; } = "";
    public string? Inner { get; set; }
    public long PathId { get; set; }
    public long TexturePathId { get; set; }
    public float PixelsPerUnit { get; set; } = 100f;
    public string? CacheFile { get; set; }
}

/// <summary>
/// Manifest of assets added during patching, written as a versioned schema v1 JSON document.
/// </summary>
public sealed class AddedAssetsManifest
{
    public const int CurrentSchemaVersion = 1;

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;

    [JsonPropertyName("assets")]
    public List<AddedAssetRecord> Assets { get; set; } = new();

    public static string Serialize(AddedAssetsManifest manifest)
    {
        if (manifest == null) throw new ArgumentNullException(nameof(manifest));
        return JsonSerializer.Serialize(manifest, AssetJsonContext.Default.AddedAssetsManifest);
    }

    public static AddedAssetsManifest Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new AddedAssetsManifest();

        using JsonDocument doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            List<AddedAssetRecord>? legacy = JsonSerializer.Deserialize(json, AssetJsonContext.Default.ListAddedAssetRecord);
            return new AddedAssetsManifest
            {
                SchemaVersion = CurrentSchemaVersion,
                Assets = legacy ?? new List<AddedAssetRecord>()
            };
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            AddedAssetsManifest? env = JsonSerializer.Deserialize(json, AssetJsonContext.Default.AddedAssetsManifest);
            return env ?? new AddedAssetsManifest();
        }

        throw new ModPatchException($"Invalid added-assets manifest JSON root kind: {root.ValueKind}.");
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(AddedAssetsManifest))]
[JsonSerializable(typeof(AddedAssetRecord))]
[JsonSerializable(typeof(List<AddedAssetRecord>))]
internal partial class AssetJsonContext : JsonSerializerContext
{
}
