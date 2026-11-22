using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetBundleModifier.Generator;

public sealed class SyncManifestHandle
{
    public string Symbol { get; set; } = "";
    public string File { get; set; } = "";
    public string? Inner { get; set; }
    public long PathId { get; set; }
    public string ClassName { get; set; } = "";
    public string CSharpType { get; set; } = "";
    public string? ExpectedTypeName { get; set; }
    public string AssetName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Resolved { get; set; }
}

public sealed class SyncManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string GameName { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    public List<SyncManifestHandle> Handles { get; set; } = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(SyncManifest manifest)
        => JsonSerializer.Serialize(manifest, JsonOptions);

    public static SyncManifest? TryLoad(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<SyncManifest>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
    }
}

public sealed class SyncManifestDiffResult
{
    public List<SyncManifestHandle> Added { get; } = new();
    public List<SyncManifestHandle> Removed { get; } = new();
    public List<(SyncManifestHandle Old, SyncManifestHandle New)> MovedPathId { get; } = new();
    public List<(SyncManifestHandle Old, SyncManifestHandle New)> TypeChanged { get; } = new();

    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || MovedPathId.Count > 0 || TypeChanged.Count > 0;

    public static SyncManifestDiffResult Compute(SyncManifest? previous, SyncManifest current)
    {
        var diff = new SyncManifestDiffResult();
        if (previous == null)
        {
            diff.Added.AddRange(current.Handles);
            return diff;
        }

        static (string File, string Inner, long PathId) ByAddr(SyncManifestHandle h)
            => (h.File, h.Inner ?? "", h.PathId);

        static (string File, string Inner, string Symbol) BySym(SyncManifestHandle h)
            => (h.File, h.Inner ?? "", h.Symbol);

        var prevByAddr = previous.Handles.ToDictionary(ByAddr);
        var currByAddr = current.Handles.ToDictionary(ByAddr);

        var unmatchedOld = new List<SyncManifestHandle>();
        var unmatchedNew = new List<SyncManifestHandle>();

        foreach (SyncManifestHandle prev in previous.Handles)
        {
            if (currByAddr.TryGetValue(ByAddr(prev), out SyncManifestHandle? curr))
            {
                if (!string.Equals(prev.CSharpType, curr.CSharpType, StringComparison.Ordinal))
                    diff.TypeChanged.Add((prev, curr));
            }
            else
            {
                unmatchedOld.Add(prev);
            }
        }

        foreach (SyncManifestHandle curr in current.Handles)
        {
            if (!prevByAddr.ContainsKey(ByAddr(curr)))
                unmatchedNew.Add(curr);
        }

        // Pair unique symbol matches inside the same container as moved PathIds
        var oldBySym = unmatchedOld.GroupBy(BySym).ToDictionary(g => g.Key, g => g.ToList());
        var pairedOld = new HashSet<SyncManifestHandle>();
        foreach (SyncManifestHandle curr in unmatchedNew)
        {
            if (oldBySym.TryGetValue(BySym(curr), out List<SyncManifestHandle>? candidates) && candidates.Count == 1)
            {
                SyncManifestHandle old = candidates[0];
                if (pairedOld.Add(old))
                {
                    diff.MovedPathId.Add((old, curr));
                    if (!string.Equals(old.CSharpType, curr.CSharpType, StringComparison.Ordinal))
                        diff.TypeChanged.Add((old, curr));
                    continue;
                }
            }
            diff.Added.Add(curr);
        }

        foreach (SyncManifestHandle old in unmatchedOld)
        {
            if (!pairedOld.Contains(old))
                diff.Removed.Add(old);
        }

        return diff;
    }

    public string FormatSummary()
    {
        var sb = new StringBuilder();
        sb.Append($"sync-types diff: +{Added.Count} added, -{Removed.Count} removed, {MovedPathId.Count} moved PathID, {TypeChanged.Count} type-changed");
        foreach (var (oldH, newH) in MovedPathId.Take(10))
            sb.AppendLine().Append($"  MOVED: {oldH.Symbol} ({oldH.PathId} -> {newH.PathId})");
        foreach (var (oldH, newH) in TypeChanged.Take(10))
            sb.AppendLine().Append($"  TYPE:  {newH.Symbol} ({oldH.CSharpType} -> {newH.CSharpType})");
        foreach (SyncManifestHandle h in Removed.Take(10))
            sb.AppendLine().Append($"  DEL:   {h.Symbol} (#{h.PathId})");
        return sb.ToString();
    }
}
