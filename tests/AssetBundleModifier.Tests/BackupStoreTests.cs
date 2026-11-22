using AssetBundleModifier;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class BackupStoreTests
{
    [Fact]
    public void BacksUpDetectsUpdatesAndRevertsCleanly()
    {
        string root = Path.Combine(Path.GetTempPath(), "abm-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string target = Path.Combine(root, "StreamingAssets", "test.bundle");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "original-bytes");

            var store = new BackupStore(root);
            string readPath = store.EnsureBackupAndGetReadPath(target);
            Assert.NotEqual(target, readPath);
            Assert.Equal("original-bytes", File.ReadAllText(readPath));

            File.WriteAllText(target, "patched-bytes");
            store.RecordPatched(target);
            store.Save();

            var store2 = new BackupStore(root);
            Assert.Equal("original-bytes", File.ReadAllText(store2.GetOriginalReadPath(target)));

            int reverted = store2.Revert();
            Assert.Equal(1, reverted);
            Assert.Equal("original-bytes", File.ReadAllText(target));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
