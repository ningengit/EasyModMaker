using System.Net.Http;
using System.Security.Cryptography;

namespace AssetBundleModifier;

/// <summary>
/// Resolves Unity <c>classdata.tpk</c> from explicit options, <c>ABM_CLASSDATA</c>, local cache,
/// or one-time verified HTTPS download from the pinned upstream UABEA v8 release.
/// </summary>
public static class ClassDataResolver
{
    public const string EnvVarName = "ABM_CLASSDATA";
    public const string PinnedUrl = "https://raw.githubusercontent.com/nesrak1/UABEA/v8/ReleaseFiles/classdata.tpk";
    public const string PinnedSha256 = "129E1F80F930415DB6779FE6089AFA75280CB51462BCEE812BEAB6CD81A764C6";
    public const string CachedFileName = "classdata-uabea-v8.tpk";

    private static readonly object SyncGate = new();
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static string GetDefaultCacheDirectory(PatchOptions? options = null)
    {
        if (!string.IsNullOrWhiteSpace(options?.ClassDataCacheDirectory))
            return Path.GetFullPath(options!.ClassDataCacheDirectory!);

        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApp))
            localApp = AppContext.BaseDirectory;

        return Path.Combine(localApp, "AssetBundleModifier", "cache");
    }

    public static string Resolve(
        PatchOptions? options = null,
        Action<string>? log = null,
        Func<string, byte[]>? httpFetcher = null)
    {
        if (!string.IsNullOrWhiteSpace(options?.ClassDataPath))
        {
            string explicitPath = Path.GetFullPath(options!.ClassDataPath!);
            if (!File.Exists(explicitPath))
                throw new ModPatchException($"Specified classdata file does not exist: {explicitPath}");
            return explicitPath;
        }

        string? envPath = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            string fullEnvPath = Path.GetFullPath(envPath);
            if (!File.Exists(fullEnvPath))
                throw new ModPatchException($"{EnvVarName} points to a missing file: {fullEnvPath}");
            return fullEnvPath;
        }

        string cacheDir = GetDefaultCacheDirectory(options);
        string cachedPath = Path.Combine(cacheDir, CachedFileName);

        lock (SyncGate)
        {
            if (File.Exists(cachedPath))
            {
                string cachedHash = ComputeSha256Hex(File.ReadAllBytes(cachedPath));
                if (!string.Equals(cachedHash, PinnedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModPatchException(
                        $"Cached classdata.tpk at '{cachedPath}' failed SHA-256 verification " +
                        $"(expected {PinnedSha256}, actual {cachedHash}). Delete the corrupted file or supply --classdata / {EnvVarName}.");
                }
                return cachedPath;
            }

            if (!Uri.TryCreate(PinnedUrl, UriKind.Absolute, out Uri? uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new ModPatchException($"Refusing non-HTTPS classdata URL: {PinnedUrl}");
            }

            log?.Invoke($"classdata.tpk not found locally; downloading from {PinnedUrl} ...");
            byte[] downloaded;
            try
            {
                downloaded = httpFetcher != null
                    ? httpFetcher(PinnedUrl)
                    : DownloadBytes(PinnedUrl);
            }
            catch (Exception ex) when (ex is not ModPatchException)
            {
                throw new ModPatchException(
                    $"Failed to download classdata.tpk from {PinnedUrl}: {ex.Message}\n" +
                    $"Offline/manual setup:\n" +
                    $"  1. Download {PinnedUrl}\n" +
                    $"  2. Verify SHA-256 equals {PinnedSha256}\n" +
                    $"  3. Place it at '{cachedPath}', set {EnvVarName}=<path>, or pass --classdata <path>.",
                    ex);
            }

            string actualHash = ComputeSha256Hex(downloaded);
            if (!string.Equals(actualHash, PinnedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new ModPatchException(
                    $"Downloaded classdata.tpk from {PinnedUrl} failed SHA-256 verification and was NOT saved " +
                    $"(expected {PinnedSha256}, actual {actualHash}).");
            }

            Directory.CreateDirectory(cacheDir);
            string tempPath = cachedPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tempPath, downloaded);
                if (File.Exists(cachedPath)) File.Delete(cachedPath);
                File.Move(tempPath, cachedPath);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }

            log?.Invoke($"Verified SHA-256 ({PinnedSha256}) and cached classdata.tpk at: {cachedPath}");
            return cachedPath;
        }
    }

    internal static string ComputeSha256Hex(byte[] data)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(data);
        return BitConverter.ToString(hash).Replace("-", "");
    }

    private static byte[] DownloadBytes(string url)
        => SharedHttp.GetByteArrayAsync(url).GetAwaiter().GetResult();
}
