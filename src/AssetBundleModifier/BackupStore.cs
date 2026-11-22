using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace AssetBundleModifier;

/// <summary>
/// Stores one pristine backup of each modified game file inside the game's data folder and detects external updates.
/// </summary>
public sealed class BackupStore
{
    private readonly object gate = new();
    private readonly ConcurrentDictionary<string, object> fileGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string dataDir;
    private readonly string backupDir;
    private readonly string manifestPath;
    private readonly Action<string>? log;
    private readonly Dictionary<string, string> patched;
    private readonly HashSet<string> prepared = new(StringComparer.OrdinalIgnoreCase);

    public string BackupDirectory => backupDir;

    public BackupStore(string dataDir, string backupDirectoryName = "_modbackup", Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(dataDir))
            throw new ArgumentException("Data directory cannot be empty.", nameof(dataDir));
        if (string.IsNullOrWhiteSpace(backupDirectoryName))
            throw new ArgumentException("Backup directory name cannot be empty.", nameof(backupDirectoryName));

        this.dataDir = Path.GetFullPath(dataDir);
        backupDir = Path.Combine(this.dataDir, backupDirectoryName);
        manifestPath = Path.Combine(backupDir, "manifest.json");
        this.log = log;

        patched = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(manifestPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), AssetJsonContext.Default.DictionaryStringString);
                if (loaded != null)
                {
                    foreach (KeyValuePair<string, string> kv in loaded)
                        patched[kv.Key.Replace('\\', '/')] = kv.Value;
                }
            }
            catch
            {
                // Unreadable manifest: treat files as unpatched so pristine files are not overwritten by stale backups.
            }
        }
    }

    private string Rel(string fullPath) => PathUtil.GetRelativePath(dataDir, fullPath).Replace('\\', '/');

    public string EnsureBackupAndGetReadPath(string fullPath)
    {
        string rel = Rel(fullPath);
        string backup = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));
        lock (fileGates.GetOrAdd(rel, _ => new object()))
        {
            lock (gate)
            {
                if (prepared.Contains(rel) && File.Exists(backup))
                    return backup;
            }

            string? stored;
            lock (gate) patched.TryGetValue(rel, out stored);

            if (File.Exists(backup) && stored != null && MatchesPatched(fullPath, stored))
            {
                lock (gate) prepared.Add(rel);
                return backup;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Copy(fullPath, backup, overwrite: true);
            lock (gate)
            {
                patched.Remove(rel);
                prepared.Add(rel);
            }
            log?.Invoke($"  backed up {rel}");
            return backup;
        }
    }

    public string GetOriginalReadPath(string fullPath)
    {
        string rel = Rel(fullPath);
        string backup = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));
        string? stored;
        lock (gate)
        {
            if (!patched.TryGetValue(rel, out stored))
                return fullPath;
        }
        return File.Exists(backup) && MatchesPatched(fullPath, stored!) ? backup : fullPath;
    }

    public void PreserveOriginalBeforeReplace(string fullPath)
    {
        string rel = Rel(fullPath);
        string backup = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));
        lock (fileGates.GetOrAdd(rel, _ => new object()))
        {
            string? stored;
            lock (gate) patched.TryGetValue(rel, out stored);

            if (File.Exists(backup) && stored != null && MatchesPatched(fullPath, stored))
                return;

            if (File.Exists(fullPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                if (File.Exists(backup)) File.Delete(backup);
                File.Move(fullPath, backup);
                lock (gate)
                {
                    patched.Remove(rel);
                    prepared.Add(rel);
                }
                log?.Invoke($"  backed up {rel}");
            }
        }
    }

    public void RestoreBackupOnFailure(string fullPath)
    {
        string rel = Rel(fullPath);
        string backup = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));
        lock (fileGates.GetOrAdd(rel, _ => new object()))
        {
            lock (gate) patched.Remove(rel);
            if (File.Exists(backup))
            {
                try { File.Copy(backup, fullPath, overwrite: true); } catch { }
            }
        }
    }

    public void RecordPatched(string fullPath)
    {
        string fingerprint = GetFingerprint(fullPath);
        lock (gate) patched[Rel(fullPath)] = fingerprint;
    }

    public void Save()
    {
        lock (gate)
        {
            Directory.CreateDirectory(backupDir);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(patched, AssetJsonContext.Default.DictionaryStringString));
        }
    }

    public int Revert()
    {
        lock (gate)
        {
            int restored = 0;
            foreach (KeyValuePair<string, string> kv in patched.ToList())
            {
                string rel = kv.Key;
                string stored = kv.Value;
                string full = Path.Combine(dataDir, rel.Replace('/', Path.DirectorySeparatorChar));
                string backup = Path.Combine(backupDir, rel.Replace('/', Path.DirectorySeparatorChar));

                if (!File.Exists(backup))
                {
                    log?.Invoke($"  no backup for {rel}, skipped");
                }
                else if (MatchesPatched(full, stored))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    File.Copy(backup, full, overwrite: true);
                    log?.Invoke($"  restored {rel}");
                    restored++;
                }
                else
                {
                    log?.Invoke($"  {rel} was changed after patching (game update?), left alone");
                }

                patched.Remove(rel);
            }

            Directory.CreateDirectory(backupDir);
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(patched, AssetJsonContext.Default.DictionaryStringString));
            return restored;
        }
    }

    private static string GetFingerprint(string path)
    {
        var info = new FileInfo(path);
        return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
    }

    private static bool MatchesPatched(string path, string stored)
    {
        if (!File.Exists(path)) return false;
        if (stored.IndexOf(':') >= 0)
            return GetFingerprint(path) == stored;
        return string.Equals(ComputeSha256Hex(path), stored, StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSha256Hex(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        byte[] hash = sha.ComputeHash(fs);
        return BitConverter.ToString(hash).Replace("-", "");
    }
}
