namespace AssetBundleModifier;

/// <summary>
/// Stable address of a serialized asset inside a Unity <c>.assets</c> file or AssetBundle.
/// </summary>
public readonly record struct AssetAddress
{
    public string File { get; }
    public string? Inner { get; }
    public long PathId { get; }
    public string? ExpectedTypeName { get; }
    public string? ExpectedName { get; }

    public AssetAddress(
        string file,
        long pathId,
        string? inner = null,
        string? expectedTypeName = null,
        string? expectedName = null)
    {
        if (string.IsNullOrWhiteSpace(file))
            throw new ArgumentException("Asset file path cannot be empty.", nameof(file));

        File = NormalizeFilePath(file);
        PathId = pathId;
        Inner = string.IsNullOrWhiteSpace(inner) ? null : inner!.Trim();
        ExpectedTypeName = string.IsNullOrWhiteSpace(expectedTypeName) ? null : expectedTypeName!.Trim();
        ExpectedName = string.IsNullOrWhiteSpace(expectedName) ? null : expectedName!.Trim();
    }

    public AssetContainer Container => new(File, Inner);

    public string DisplayLocation => Inner == null ? File : $"{File} > {Inner}";

    public override string ToString()
        => ExpectedName != null
            ? $"{DisplayLocation} #{PathId} ({ExpectedName})"
            : $"{DisplayLocation} #{PathId}";

    internal static string NormalizeFilePath(string file)
        => file.Trim().Replace('\\', '/').TrimStart('/');
}

/// <summary>
/// Identifies a Unity <c>.assets</c> file or a single inner serialized file inside an AssetBundle.
/// </summary>
public readonly record struct AssetContainer
{
    public string File { get; }
    public string? Inner { get; }

    public AssetContainer(string file, string? inner = null)
    {
        if (string.IsNullOrWhiteSpace(file))
            throw new ArgumentException("Container file path cannot be empty.", nameof(file));

        File = AssetAddress.NormalizeFilePath(file);
        Inner = string.IsNullOrWhiteSpace(inner) ? null : inner!.Trim();
    }

    public string DisplayLocation => Inner == null ? File : $"{File} > {Inner}";

    public override string ToString() => DisplayLocation;
}
