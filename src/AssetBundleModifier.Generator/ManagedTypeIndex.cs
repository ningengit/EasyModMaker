using Mono.Cecil;

namespace AssetBundleModifier.Generator;

public sealed record ResolvedManagedType(
    string CSharpType,
    string ShortTypeName,
    string? ExpectedTypeName,
    bool Resolved);

/// <summary>
/// Indexes managed game and Unity assemblies via Mono.Cecil in memory (no assembly locks or AppDomain pollution)
/// so asset scripts and native Unity classes resolve deterministically to compile-safe C# type names.
/// </summary>
public sealed class ManagedTypeIndex : IDisposable
{
    public const string RawAssetCSharpType = "global::AssetBundleModifier.RawAsset";

    private readonly HashSet<string> publicizedAssemblies;
    private readonly Dictionary<string, AssemblyEntry> assemblies = new(StringComparer.OrdinalIgnoreCase);

    private sealed class AssemblyEntry
    {
        public required string Name { get; init; }
        public required ModuleDefinition Module { get; init; }
        public required Dictionary<(string Namespace, string ClassName), TypeDefinition> Types { get; init; }
    }

    private ManagedTypeIndex(HashSet<string> publicizedAssemblies)
    {
        this.publicizedAssemblies = publicizedAssemblies;
    }

    public static ManagedTypeIndex Load(string managedDirectory, IEnumerable<string>? publicizedAssemblies = null)
    {
        var pubSet = new HashSet<string>(
            publicizedAssemblies ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
        var index = new ManagedTypeIndex(pubSet);

        if (!Directory.Exists(managedDirectory))
            return index;

        foreach (string dll in Directory.GetFiles(managedDirectory, "*.dll"))
        {
            string asmName = Path.GetFileNameWithoutExtension(dll);
            try
            {
                byte[] bytes = File.ReadAllBytes(dll);
                var module = ModuleDefinition.ReadModule(new MemoryStream(bytes));
                var types = new Dictionary<(string Namespace, string ClassName), TypeDefinition>();
                foreach (TypeDefinition t in module.GetTypes())
                {
                    if (t.FullName == "<Module>") continue;
                    RegisterType(types, t);
                }

                index.assemblies[asmName] = new AssemblyEntry
                {
                    Name = asmName,
                    Module = module,
                    Types = types
                };
            }
            catch
            {
                // Skip native/unreadable DLLs cleanly.
            }
        }

        return index;
    }

    private static void RegisterType(Dictionary<(string Namespace, string ClassName), TypeDefinition> map, TypeDefinition type)
    {
        if (!type.IsNested)
        {
            string ns = type.Namespace ?? "";
            if (!map.ContainsKey((ns, type.Name)))
                map[(ns, type.Name)] = type;
            return;
        }

        // Compute outer namespace and Outer.Inner path for nested Unity script types
        var names = new Stack<string>();
        TypeDefinition cur = type;
        while (cur.IsNested)
        {
            names.Push(cur.Name);
            cur = cur.DeclaringType;
        }
        names.Push(cur.Name);
        string rootNs = cur.Namespace ?? "";
        string nestedName = string.Join(".", names);
        if (!map.ContainsKey((rootNs, nestedName)))
            map[(rootNs, nestedName)] = type;
    }

    public ResolvedManagedType ResolveMonoScript(string? assemblyName, string? ns, string? className)
    {
        if (string.IsNullOrWhiteSpace(className))
            return Unresolved();

        string normalizedAsm = StripDllExtension(assemblyName);
        string normNs = (ns ?? "").Trim();
        string normCls = className!.Trim().Replace('/', '.').Replace('+', '.');

        TypeDefinition? found = null;
        string? ownerAsm = null;

        if (!string.IsNullOrEmpty(normalizedAsm) && assemblies.TryGetValue(normalizedAsm, out AssemblyEntry? entry))
        {
            if (entry.Types.TryGetValue((normNs, normCls), out found))
                ownerAsm = entry.Name;
        }

        if (found == null)
        {
            foreach (AssemblyEntry candidate in assemblies.Values)
            {
                if (candidate.Types.TryGetValue((normNs, normCls), out found))
                {
                    ownerAsm = candidate.Name;
                    break;
                }
            }
        }

        if (found == null || ownerAsm == null)
            return Unresolved();

        if (!IsUsableInGeneratedCode(found, ownerAsm))
            return Unresolved();

        string csharpName = FormatCSharpGlobalName(found);
        string expected = string.IsNullOrEmpty(normNs) ? normCls : $"{normNs}.{normCls}";
        string shortName = StripArity(found.Name);
        return new ResolvedManagedType(csharpName, shortName, expected, Resolved: true);
    }

    public ResolvedManagedType ResolveNativeUnityClass(string unityClassName)
    {
        if (string.IsNullOrWhiteSpace(unityClassName))
            return Unresolved();

        string cls = unityClassName.Trim();

        // Check UnityEngine.* and Unity.* assemblies first (prefer UnityEngine.<cls> then UnityEngine.UI.<cls>)
        foreach (string nsCandidate in new[] { "UnityEngine", "UnityEngine.UI", "UnityEngine.Rendering", "UnityEngine.Video" })
        {
            foreach (AssemblyEntry asm in assemblies.Values)
            {
                if (!asm.Name.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase) &&
                    !asm.Name.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (asm.Types.TryGetValue((nsCandidate, cls), out TypeDefinition? td) &&
                    IsUsableInGeneratedCode(td, asm.Name))
                {
                    return new ResolvedManagedType(
                        FormatCSharpGlobalName(td),
                        StripArity(td.Name),
                        cls,
                        Resolved: true);
                }
            }
        }

        // General search across all assemblies in case a Unity type lives in a module without UnityEngine prefix
        foreach (AssemblyEntry asm in assemblies.Values)
        {
            if (asm.Types.TryGetValue(("UnityEngine", cls), out TypeDefinition? td) &&
                IsUsableInGeneratedCode(td, asm.Name))
            {
                return new ResolvedManagedType(
                    FormatCSharpGlobalName(td),
                    StripArity(td.Name),
                    cls,
                    Resolved: true);
            }
        }

        return new ResolvedManagedType(RawAssetCSharpType, cls, cls, Resolved: false);
    }

    private bool IsUsableInGeneratedCode(TypeDefinition type, string assemblyName)
    {
        bool asmPublicized = publicizedAssemblies.Contains(assemblyName);

        for (TypeDefinition? cur = type; cur != null; cur = cur.DeclaringType)
        {
            if (cur.HasGenericParameters)
                return false;

            if (cur.Name.IndexOfAny(new[] { '<', '>', '$', '`' }) >= 0)
                return false;

            bool visible = cur.IsNested ? cur.IsNestedPublic : cur.IsPublic;
            if (!visible && !asmPublicized)
                return false;
        }

        return true;
    }

    private static string FormatCSharpGlobalName(TypeDefinition type)
    {
        var chain = new Stack<string>();
        TypeDefinition cur = type;
        while (cur.IsNested)
        {
            chain.Push(StripArity(cur.Name));
            cur = cur.DeclaringType;
        }
        chain.Push(StripArity(cur.Name));

        string ns = cur.Namespace ?? "";
        string joined = string.Join(".", chain);
        return string.IsNullOrEmpty(ns) ? $"global::{joined}" : $"global::{ns}.{joined}";
    }

    private static string StripArity(string name)
    {
        int idx = name.IndexOf('`');
        return idx >= 0 ? name.Substring(0, idx) : name;
    }

    private static string StripDllExtension(string? assemblyName)
    {
        if (string.IsNullOrWhiteSpace(assemblyName)) return "";
        string trimmed = assemblyName!.Trim();
        return trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? trimmed.Substring(0, trimmed.Length - 4)
            : trimmed;
    }

    private static ResolvedManagedType Unresolved()
        => new(RawAssetCSharpType, "RawAsset", null, Resolved: false);

    public void Dispose()
    {
        foreach (AssemblyEntry entry in assemblies.Values)
            entry.Module.Dispose();
        assemblies.Clear();
    }
}
