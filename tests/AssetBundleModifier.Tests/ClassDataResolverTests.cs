using System.Net.Http;
using System.Text;
using AssetBundleModifier;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class ClassDataResolverTests
{
    [Fact]
    public void ExplicitPathTakesPrecedenceWithoutDownload()
    {
        string temp = Path.Combine(Path.GetTempPath(), "abm-cd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? prevEnv = Environment.GetEnvironmentVariable(ClassDataResolver.EnvVarName);
        try
        {
            string explicitFile = Path.Combine(temp, "custom.tpk");
            File.WriteAllBytes(explicitFile, Encoding.ASCII.GetBytes("dummy"));
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, Path.Combine(temp, "missing.tpk"));

            bool fetched = false;
            var opts = new PatchOptions { ClassDataPath = explicitFile, ClassDataCacheDirectory = temp };
            string resolved = ClassDataResolver.Resolve(opts, _ => { }, _ => { fetched = true; return []; });

            Assert.False(fetched);
            Assert.Equal(Path.GetFullPath(explicitFile), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, prevEnv);
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void EnvVarTakesPrecedenceWithoutDownload()
    {
        string temp = Path.Combine(Path.GetTempPath(), "abm-cd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? prevEnv = Environment.GetEnvironmentVariable(ClassDataResolver.EnvVarName);
        try
        {
            string envFile = Path.Combine(temp, "env.tpk");
            File.WriteAllBytes(envFile, Encoding.ASCII.GetBytes("dummy"));
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, envFile);

            bool fetched = false;
            var opts = new PatchOptions { ClassDataCacheDirectory = temp };
            string resolved = ClassDataResolver.Resolve(opts, _ => { }, _ => { fetched = true; return []; });

            Assert.False(fetched);
            Assert.Equal(Path.GetFullPath(envFile), resolved);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, prevEnv);
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DownloadedBytesWithBadShaFailClosedWithoutWritingCache()
    {
        string temp = Path.Combine(Path.GetTempPath(), "abm-cd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? prevEnv = Environment.GetEnvironmentVariable(ClassDataResolver.EnvVarName);
        try
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, null);
            var logs = new List<string>();
            var opts = new PatchOptions { ClassDataCacheDirectory = temp };

            ModPatchException ex = Assert.Throws<ModPatchException>(() =>
                ClassDataResolver.Resolve(opts, logs.Add, url => Encoding.ASCII.GetBytes("tampered")));

            Assert.Contains("failed SHA-256 verification", ex.Message);
            Assert.Contains(ClassDataResolver.PinnedUrl, string.Join("\n", logs));
            Assert.False(File.Exists(Path.Combine(temp, ClassDataResolver.CachedFileName)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, prevEnv);
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }

    [Fact]
    public void OfflineFailureExplainsManualInstructions()
    {
        string temp = Path.Combine(Path.GetTempPath(), "abm-cd-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string? prevEnv = Environment.GetEnvironmentVariable(ClassDataResolver.EnvVarName);
        try
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, null);
            var opts = new PatchOptions { ClassDataCacheDirectory = temp };

            ModPatchException ex = Assert.Throws<ModPatchException>(() =>
                ClassDataResolver.Resolve(opts, _ => { }, _ => throw new HttpRequestException("No network")));

            Assert.Contains(ClassDataResolver.PinnedUrl, ex.Message);
            Assert.Contains(ClassDataResolver.PinnedSha256, ex.Message);
            Assert.Contains("--classdata", ex.Message);
            Assert.Contains(ClassDataResolver.EnvVarName, ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClassDataResolver.EnvVarName, prevEnv);
            try { Directory.Delete(temp, recursive: true); } catch { }
        }
    }
}
