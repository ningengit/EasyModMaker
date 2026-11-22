using AssetBundleModifier;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class AssetPatcherTests
{
    private sealed class DummyType
    {
        public string m_text = "";
    }

    [Fact]
    public void ApplyFailsAtomicallyDuringVerificationWithoutCreatingBackupsOrModifyingDisk()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "abm-patcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dummyTpk = Path.Combine(tempDir, "dummy.tpk");
        File.WriteAllBytes(dummyTpk, "TPK*dummy"u8.ToArray());

        try
        {
            var plan = new ModPlan();
            plan.Edit(new Handle<DummyType>("missing_file.assets", 1)).Set(x => x.m_text, "test");

            using var patcher = new AssetPatcher(tempDir, new PatchOptions { ClassDataPath = dummyTpk });
            PatchResult result = patcher.Apply(plan);

            Assert.False(result.Success);
            Assert.Equal(0, result.FilesModified);
            Assert.Equal(0, result.OperationsApplied);
            Assert.NotEmpty(result.Errors);
            Assert.False(Directory.Exists(Path.Combine(tempDir, "_modbackup")));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
