namespace AssetBundleModifier;

/// <summary>
/// Cross-platform case-tolerant path helpers compatible with netstandard2.0.
/// </summary>
public static class PathUtil
{
    private static readonly char[] Separators = { '/', '\\' };

    public static string Combine(string root, string relative)
    {
        if (string.IsNullOrEmpty(root)) throw new ArgumentException("Root path cannot be empty.", nameof(root));
        if (string.IsNullOrEmpty(relative)) return Path.GetFullPath(root);

        string current = root;
        foreach (string part in relative.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(current, part);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                current = candidate;
                continue;
            }

            string? found = null;
            if (Directory.Exists(current))
            {
                found = Directory.EnumerateFileSystemEntries(current)
                    .FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase));
            }
            current = found ?? candidate;
        }
        return Path.GetFullPath(current);
    }

    public static string ResolveLocal(string baseDirectory, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Local asset path cannot be empty.", nameof(path));

        string resolved = Path.IsPathRooted(path) ? Path.GetFullPath(path) : Combine(baseDirectory, path);

        // If a .wav path was specified, fall back transparently to .ogg if present.
        if (!File.Exists(resolved) && resolved.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            string oggCandidate = Path.ChangeExtension(resolved, ".ogg");
            if (File.Exists(oggCandidate)) return oggCandidate;
        }

        return resolved;
    }

    public static string GetRelativePath(string relativeTo, string path)
    {
        string fromFull = NormalizeDir(relativeTo);
        string toFull = Path.GetFullPath(path);

        string rootFrom = Path.GetPathRoot(fromFull) ?? "";
        string rootTo = Path.GetPathRoot(toFull) ?? "";
        StringComparison cmp = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(rootFrom, rootTo, cmp))
            return toFull;

        string[] fromParts = TrimRoot(fromFull, rootFrom).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        string[] toParts = TrimRoot(toFull, rootTo).Split(Separators, StringSplitOptions.RemoveEmptyEntries);

        int common = 0;
        while (common < fromParts.Length && common < toParts.Length &&
               string.Equals(fromParts[common], toParts[common], cmp))
        {
            common++;
        }

        var parts = new List<string>();
        for (int i = common; i < fromParts.Length; i++) parts.Add("..");
        for (int i = common; i < toParts.Length; i++) parts.Add(toParts[i]);

        return parts.Count == 0 ? "." : string.Join(Path.DirectorySeparatorChar.ToString(), parts);
    }

    private static string NormalizeDir(string path)
        => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string TrimRoot(string full, string root)
        => root.Length > 0 && full.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? full.Substring(root.Length)
            : full;
}
