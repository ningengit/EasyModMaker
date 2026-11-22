using AssetsTools.NET;

namespace AssetBundleModifier;

/// <summary>
/// Configuration for <see cref="AssetPatcher"/> and <see cref="ClassDataResolver"/> runs.
/// </summary>
public sealed class PatchOptions
{
    /// <summary>
    /// Base directory for resolving relative mod source assets (textures, audio). Defaults to <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public string ModBaseDirectory { get; set; } = AppContext.BaseDirectory;

    /// <summary>
    /// Explicit path to <c>classdata.tpk</c>, or <c>null</c> to use <c>ABM_CLASSDATA</c> / cache / Option A HTTPS auto-fetch.
    /// </summary>
    public string? ClassDataPath { get; set; }

    /// <summary>
    /// Optional cache folder for auto-fetched <c>classdata.tpk</c> (defaults to <c>%LocalAppData%/AssetBundleModifier/cache</c>).
    /// </summary>
    public string? ClassDataCacheDirectory { get; set; }

    /// <summary>
    /// Backup directory name created inside the game's <c>*_Data</c> folder.
    /// </summary>
    public string BackupDirectoryName { get; set; } = "_modbackup";

    /// <summary>
    /// Relative path inside <c>*_Data</c> where added-asset metadata is written for runtime lookup (defaults to <c>Mods/added_assets.json</c>).
    /// </summary>
    public string AddedAssetsManifestRelativePath { get; set; } = "Mods/added_assets.json";

    /// <summary>
    /// Unity container key prefix for newly added assets (defaults to <c>"assets/mods"</c>).
    /// </summary>
    public string AddedAssetContainerPrefix { get; set; } = "assets/mods";

    /// <summary>
    /// Optional override for repacked AssetBundle compression (<c>null</c> = fast LZ4 for compressed bundles, uncompressed stays uncompressed).
    /// </summary>
    public AssetBundleCompressionType? BundleCompressionOverride { get; set; }
}
