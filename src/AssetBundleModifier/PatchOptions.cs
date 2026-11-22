namespace AssetBundleModifier;

/// <summary>
/// Configuration for <c>Patcher</c> runs. All paths are relative to the target data directory or mod base directory unless rooted.
/// </summary>
public sealed class PatchOptions
{
    /// <summary>
    /// Base directory for resolving relative mod source assets (textures, audio). Defaults to <see cref="AppContext.BaseDirectory"/>.
    /// </summary>
    public string ModBaseDirectory { get; set; } = AppContext.BaseDirectory;

    /// <summary>
    /// Path to <c>classdata.tpk</c>, or <c>null</c> to use environment/cache/auto-fetch discovery when needed.
    /// </summary>
    public string? ClassDataPath { get; set; }

    /// <summary>
    /// Backup directory name created inside the game's <c>*_Data</c> folder.
    /// </summary>
    public string BackupDirectoryName { get; set; } = "_modbackup";

    /// <summary>
    /// Relative path inside <c>*_Data</c> where added-asset metadata is written for runtime lookup (defaults to <c>Mods/added_assets.json</c>).
    /// </summary>
    public string AddedAssetsManifestRelativePath { get; set; } = "Mods/added_assets.json";
}
