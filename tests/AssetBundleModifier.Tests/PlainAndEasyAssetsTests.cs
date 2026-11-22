#if NET
using PlainAndEasyInjector;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class PlainAndEasyAssetsTests
{
    [Fact]
    public void AssetsReadsConfigurableManifestRelativePathForBothV1EnvelopeAndLegacyArray()
    {
        string temp = Path.Combine(Path.GetTempPath(), "pae-assets-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? prevData = Assets.DataFolderOverride;
        string? prevArea = Assets.ActiveAreaOverride;
        string prevRel = Assets.ManifestRelativePath;
        try
        {
            string customDir = Path.Combine(temp, "CustomMod");
            Directory.CreateDirectory(customDir);
            string manifestPath = Path.Combine(customDir, "added_assets.json");

            Assets.DataFolderOverride = temp;
            Assets.ActiveAreaOverride = "HOS_Hall_02";
            Assets.ManifestRelativePath = "CustomMod/added_assets.json";

            File.WriteAllText(manifestPath, """
            {
              "schemaVersion": 1,
              "assets": [
                {
                  "Name": "TestAudio",
                  "AssetName": "TestAudio",
                  "Kind": "Audio",
                  "File": "StreamingAssets/kh_scenes",
                  "Inner": "BuildPlayer-HOS_Hall_02.sharedAssets",
                  "PathId": 100
                }
              ]
            }
            """);
            Assets.Reload();

            AddedAssetInfo? entry = Assets.FindEntry("TestAudio", "Audio");
            Assert.NotNull(entry);
            Assert.Equal(100L, entry!.PathId);
            Assert.True(Assets.IsAreaActive(entry));

            Assets.ActiveAreaOverride = "OtherScene";
            Assert.False(Assets.IsAreaActive(entry));

            // Legacy bare array compatibility
            File.WriteAllText(manifestPath, """
            [
              {
                "Name": "LegacySprite",
                "AssetName": "LegacySprite_Spr",
                "Kind": "Sprite",
                "File": "sharedassets1.assets",
                "PathId": 200
              }
            ]
            """);
            Assets.Reload();
            AddedAssetInfo? legacy = Assets.FindEntry("LegacySprite_Spr", "Sprite");
            Assert.NotNull(legacy);
            Assert.Equal(200L, legacy!.PathId);
        }
        finally
        {
            Assets.DataFolderOverride = prevData;
            Assets.ActiveAreaOverride = prevArea;
            Assets.ManifestRelativePath = prevRel;
            Assets.Reload();
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ResolveInGameAssemblyPathFindsNetStandardInGameCopy()
    {
        string path = Patcher.ResolveInGameAssemblyPath(typeof(Patcher).Assembly);
        Assert.True(File.Exists(path), $"Expected in-game assembly at '{path}'.");
        Assert.EndsWith(Path.Combine("ingame", "PlainAndEasyInjector.dll"), path, StringComparison.OrdinalIgnoreCase);
    }
}
#endif
