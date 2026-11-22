using System.Text;

namespace AssetBundleModifier.Generator;

public sealed record ScannedAssetInfo(
    long PathId,
    string ClassName,
    string AssetName,
    string ParentGameObjectName,
    ResolvedManagedType ManagedType);

public static class IdentifierNaming
{
    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while"
    };

    private static readonly HashSet<string> ReservedMemberNames = new(StringComparer.Ordinal)
    {
        "Container", "Equals", "GetHashCode", "GetType", "ToString", "ReferenceEquals"
    };

    public static string FileToClassName(string relativeFilePath, bool includeParentDir = false)
    {
        string norm = relativeFilePath.Replace('\\', '/').TrimStart('/');
        string fileName = Path.GetFileName(norm);
        if (fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
            fileName = fileName.Substring(0, fileName.Length - ".assets".Length);

        string baseClassName = FormatAssetContainerName(fileName);
        if (!includeParentDir)
            return EnsureValidIdentifier(baseClassName);

        string? dir = Path.GetDirectoryName(norm)?.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(dir))
            return EnsureValidIdentifier(baseClassName);

        string prefix = ToPascalWords(dir!);
        return EnsureValidIdentifier(prefix + baseClassName);
    }

    public static string InnerToClassName(string innerName)
    {
        string s = innerName.Trim();
        if (s.StartsWith("BuildPlayer-", StringComparison.OrdinalIgnoreCase))
            s = s.Substring("BuildPlayer-".Length);

        string suffix = "";
        if (s.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(0, s.Length - ".sharedAssets".Length);
            suffix = "_SharedAssets";
        }
        else if (s.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
        {
            s = s.Substring(0, s.Length - ".assets".Length);
            suffix = "_Assets";
        }

        string core = SanitizeToken(s);
        string result = core + suffix;
        if (result == "Container") result = "Container_Inner";
        return EnsureValidIdentifier(result);
    }

    public static List<(ScannedAssetInfo Asset, string Symbol, string DisplayName)> AssignHandleNames(
        IReadOnlyList<ScannedAssetInfo> assets,
        string enclosingClassName)
    {
        List<ScannedAssetInfo> ordered = assets
            .OrderBy(a => a.PathId)
            .ToList();

        var initial = new List<(ScannedAssetInfo Asset, string BaseId, string RawLabel)>(ordered.Count);
        foreach (ScannedAssetInfo a in ordered)
        {
            string rawLabel = !string.IsNullOrWhiteSpace(a.AssetName)
                ? a.AssetName.Trim()
                : (!string.IsNullOrWhiteSpace(a.ParentGameObjectName)
                    ? a.ParentGameObjectName.Trim()
                    : a.ManagedType.ShortTypeName);

            string baseId = SanitizeAssetMember(rawLabel, a.ManagedType.ShortTypeName, enclosingClassName);
            initial.Add((a, baseId, rawLabel));
        }

        // Group by BaseId to decide when to qualify with ShortTypeName
        var byBase = initial.GroupBy(x => x.BaseId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var candidates = new List<(ScannedAssetInfo Asset, string Candidate, string RawLabel)>(initial.Count);

        foreach (var item in initial)
        {
            List<(ScannedAssetInfo Asset, string BaseId, string RawLabel)> grp = byBase[item.BaseId];
            string cand = item.BaseId;
            if (grp.Count > 1)
            {
                int distinctTypes = grp.Select(g => g.Asset.ManagedType.ShortTypeName).Distinct(StringComparer.Ordinal).Count();
                if (distinctTypes > 1)
                {
                    string typePart = SanitizeToken(item.Asset.ManagedType.ShortTypeName);
                    if (!cand.EndsWith("_" + typePart, StringComparison.Ordinal) &&
                        !string.Equals(cand, typePart, StringComparison.Ordinal))
                    {
                        cand = $"{cand}_{typePart}";
                    }
                }
            }
            cand = FixReservedOrEnclosing(cand, enclosingClassName);
            candidates.Add((item.Asset, cand, item.RawLabel));
        }

        var candCounts = candidates.GroupBy(x => x.Candidate, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<(ScannedAssetInfo Asset, string Symbol, string DisplayName)>(candidates.Count);

        foreach (var item in candidates)
        {
            string sym = item.Candidate;
            if (candCounts[sym] > 1 || !used.Add(sym))
            {
                string pathSuffix = item.Asset.PathId.ToString().Replace("-", "N");
                sym = FixReservedOrEnclosing($"{item.Candidate}_{pathSuffix}", enclosingClassName);
                while (!used.Add(sym))
                    sym += "_1";
            }

            result.Add((item.Asset, sym, item.RawLabel));
        }

        return result;
    }

    public static string SanitizeToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Asset";

        var sb = new StringBuilder(raw.Length);
        bool prevUnderscore = false;
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(c);
                prevUnderscore = c == '_';
            }
            else if (!prevUnderscore)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        string trimmed = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(trimmed) ? "Asset" : EnsureValidIdentifier(trimmed);
    }

    private static string SanitizeAssetMember(string rawLabel, string fallbackType, string enclosingClassName)
    {
        string tok = SanitizeToken(rawLabel);
        if (tok == "Asset" && !string.IsNullOrEmpty(fallbackType))
            tok = SanitizeToken(fallbackType);

        return FixReservedOrEnclosing(tok, enclosingClassName);
    }

    private static string FixReservedOrEnclosing(string id, string enclosingClassName)
    {
        id = EnsureValidIdentifier(id);
        if (string.Equals(id, enclosingClassName, StringComparison.Ordinal) || ReservedMemberNames.Contains(id))
            id += "_Asset";
        return id;
    }

    private static string EnsureValidIdentifier(string id)
    {
        if (string.IsNullOrEmpty(id))
            return "_Asset";

        if (char.IsDigit(id[0]))
            id = "_" + id;

        if (CSharpKeywords.Contains(id))
            id = "_" + id;

        return id;
    }

    private static string FormatAssetContainerName(string stem)
    {
        const string saPrefix = "sharedassets";
        if (stem.StartsWith(saPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string rest = stem.Substring(saPrefix.Length);
            if (rest.Length == 0 || rest.All(char.IsDigit))
                return "SharedAssets" + rest;
        }

        if (string.Equals(stem, "globalgamemanagers", StringComparison.OrdinalIgnoreCase))
            return "GlobalGameManagers";

        if (string.Equals(stem, "resources", StringComparison.OrdinalIgnoreCase))
            return "Resources";

        return ToPascalWords(stem);
    }

    private static string ToPascalWords(string input)
    {
        var sb = new StringBuilder(input.Length);
        bool capitalizeNext = true;
        foreach (char c in input)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(capitalizeNext ? char.ToUpperInvariant(c) : c);
                capitalizeNext = false;
            }
            else
            {
                capitalizeNext = true;
            }
        }
        string res = sb.ToString();
        return string.IsNullOrEmpty(res) ? "Container" : EnsureValidIdentifier(res);
    }
}
