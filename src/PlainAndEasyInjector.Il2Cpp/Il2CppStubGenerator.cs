using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Workspace;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>
/// Generates publicized stub assemblies from an Android IL2CPP APK/directory using Il2CppStudio's
/// <see cref="Il2CppStudio.Core.Lifting.StubAssemblyBuilder"/> and <see cref="ReferencePublicizer"/>.
/// BCL/framework assemblies are excluded so C# mod projects compile cleanly against the host .NET SDK.
/// </summary>
public static class Il2CppStubGenerator
{
    public static bool IsFrameworkAssemblyName(string assemblyName)
    {
        string stem = assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assemblyName[..^4]
            : assemblyName;
        return stem.Equals("mscorlib", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("netstandard", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("System", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("Mono.Security", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
               stem.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<string> GenerateStubs(
        string inputApkOrDir,
        string outputDir,
        IReadOnlySet<string>? assemblyFilter = null)
    {
        if (WindowsIl2CppLocator.TryLocate(inputApkOrDir, out var winPaths))
        {
            using var winWs = Il2CppWorkspace.Load(winPaths.GameDir, new DiagnosticCollector());
            return GenerateStubs(winWs, outputDir, assemblyFilter);
        }

        if (LinuxIl2CppLocator.TryLocate(inputApkOrDir, out var linuxPaths))
        {
            using var linuxWs = Il2CppWorkspace.Load(linuxPaths.GameDir, new DiagnosticCollector());
            return GenerateStubs(linuxWs, outputDir, assemblyFilter);
        }

        using var inputWs = ApkInputWorkspace.Open(inputApkOrDir);
        using var ws = Il2CppWorkspace.Load(inputWs.ExtractedDir, new DiagnosticCollector());
        return GenerateStubs(ws, outputDir, assemblyFilter);
    }

    internal static IReadOnlyList<string> GenerateStubs(
        Il2CppWorkspace ws,
        string outputDir,
        IReadOnlySet<string>? assemblyFilter = null)
    {
        Directory.CreateDirectory(outputDir);
        var built = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        foreach (var asm in ws.Model.Assemblies)
        {
            if (IsFrameworkAssemblyName(asm.Name))
                continue;
            if (assemblyFilter != null && !assemblyFilter.Contains(asm.Name) && !assemblyFilter.Contains(asm.ImageName))
                continue;

            int imgIdx = ws.Stubs.FindImage(asm.ImageName);
            if (imgIdx < 0)
                continue;

            var stub = ws.Stubs.GetModule(imgIdx);
            byte[]? raw = ws.Stubs.Write(stub);
            if (raw == null || raw.Length == 0)
                continue;

            built[asm.ImageName] = ReferencePublicizer.Publicize(raw);
        }

        using var resolver = new InMemoryStubResolver(ws, built);
        var written = new List<string>();
        foreach (var (imageName, publicizedBytes) in built)
        {
            byte[] normalized = NormalizeStubMetadata(publicizedBytes, resolver);
            string dest = Path.Combine(outputDir, imageName);
            File.WriteAllBytes(dest, normalized);
            written.Add(dest);
        }

        Console.WriteLine($"[PlainAndEasyInjector.Il2Cpp] Generated {written.Count} publicized stub assembly(ies) in '{outputDir}'.");
        return written;
    }

    internal static byte[]? BuildSingleNormalizedStub(Il2CppWorkspace ws, string assemblyName)
    {
        string imageName = assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assemblyName
            : assemblyName + ".dll";
        int imgIdx = ws.Stubs.FindImage(imageName);
        if (imgIdx < 0) return null;

        byte[]? raw = ws.Stubs.Write(ws.Stubs.GetModule(imgIdx));
        if (raw == null || raw.Length == 0) return null;

        using var resolver = new InMemoryStubResolver(ws, new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));
        return NormalizeStubMetadata(ReferencePublicizer.Publicize(raw), resolver);
    }

    static byte[] NormalizeStubMetadata(byte[] peBytes, IAssemblyResolver resolver)
    {
        using var inStream = new MemoryStream(peBytes);
        using var mod = ModuleDefinition.ReadModule(inStream, new ReaderParameters { AssemblyResolver = resolver });
        mod.Attributes &= ~ModuleAttributes.StrongNameSigned;
        if (mod.Assembly != null)
        {
            mod.Assembly.Name.HasPublicKey = false;
            mod.Assembly.Name.PublicKey = Array.Empty<byte>();
            mod.Assembly.Name.PublicKeyToken = Array.Empty<byte>();
        }
        foreach (var r in mod.AssemblyReferences)
        {
            if (r.PublicKey is { Length: > 0 and < 32 })
            {
                r.PublicKeyToken = r.PublicKey;
                r.PublicKey = Array.Empty<byte>();
                r.HasPublicKey = false;
            }
        }
        EnsureCompleteTypeImplementations(mod);
        using var outStream = new MemoryStream(peBytes.Length);
        mod.Write(outStream);
        return outStream.ToArray();
    }

    static void EnsureCompleteTypeImplementations(ModuleDefinition mod)
    {
        foreach (var td in mod.Types)
            EnsureTypeRecursive(mod, td);
    }

    static void EnsureTypeRecursive(ModuleDefinition mod, TypeDefinition td)
    {
        if (!td.IsInterface && !td.IsEnum && !td.IsValueType)
            EnsureTypeComplete(mod, td);

        foreach (var nested in td.NestedTypes)
            EnsureTypeRecursive(mod, nested);
    }

    static void EnsureTypeComplete(ModuleDefinition mod, TypeDefinition td)
    {
        // Collect hierarchy (derived -> base)
        var chain = new List<TypeDefinition>();
        for (TypeDefinition? cur = td; cur != null;)
        {
            chain.Add(cur);
            if (cur.BaseType == null) break;
            try { cur = cur.BaseType.Resolve(); } catch { cur = null; }
        }

        // 1) Implement any missing abstract methods from base classes on concrete types
        if (!td.IsAbstract)
        {
            foreach (var baseTd in chain.Skip(1))
            {
                foreach (var absMethod in baseTd.Methods)
                {
                    if (!absMethod.IsAbstract) continue;
                    if (HasMatchingVirtualMethod(chain, absMethod.Name, absMethod.Parameters.Count, absMethod.GenericParameters.Count))
                        continue;
                    try
                    {
                        AddThrowStubMethod(mod, td, absMethod, isExplicitOverride: false, ifaceRef: null, ownerGit: null);
                    }
                    catch
                    {
                        // Skip unresolvable generic/stripped base abstract signatures cleanly.
                    }
                }
            }
        }

        // 2) Implement any missing interface methods across all interfaces in the hierarchy
        var seenInterfaces = new HashSet<string>(StringComparer.Ordinal);
        foreach (var owner in chain)
        {
            foreach (var ii in owner.Interfaces)
            {
                var ifaceRef = ii.InterfaceType;
                if (!seenInterfaces.Add(ifaceRef.FullName)) continue;

                TypeDefinition? ifaceDef;
                try { ifaceDef = ifaceRef.Resolve(); } catch { continue; }
                if (ifaceDef == null || !ifaceDef.IsInterface) continue;

                var git = ifaceRef as GenericInstanceType;
                foreach (var im in ifaceDef.Methods)
                {
                    if (im.IsStatic) continue;
                    bool hasImpl = HasMatchingVirtualMethod(chain, im.Name, im.Parameters.Count, im.GenericParameters.Count)
                        || chain.Any(c => c.Methods.Any(m =>
                            m.HasOverrides && m.Overrides.Any(o =>
                                o.Name == im.Name && o.DeclaringType.GetElementType().FullName == ifaceDef.FullName)));
                    if (hasImpl) continue;

                    try
                    {
                        AddThrowStubMethod(mod, td, im, isExplicitOverride: true, ifaceRef: ifaceRef, ownerGit: git);
                    }
                    catch
                    {
                        // Skip unresolvable generic interface forwarding stubs safely.
                    }
                }
            }
        }
    }

    static bool HasMatchingVirtualMethod(List<TypeDefinition> chain, string name, int paramCount, int genericCount)
    {
        foreach (var t in chain)
        {
            foreach (var m in t.Methods)
            {
                if (m.IsVirtual && !m.IsAbstract && m.Name == name &&
                    m.Parameters.Count == paramCount &&
                    m.GenericParameters.Count == genericCount)
                    return true;
            }
        }
        return false;
    }

    static void AddThrowStubMethod(
        ModuleDefinition mod,
        TypeDefinition td,
        MethodDefinition source,
        bool isExplicitOverride,
        TypeReference? ifaceRef,
        GenericInstanceType? ownerGit)
    {
        string name = isExplicitOverride
            ? $"{source.DeclaringType.FullName}.{source.Name}"
            : source.Name;

        var attrs = MethodAttributes.Virtual | MethodAttributes.HideBySig;
        if (isExplicitOverride)
            attrs |= MethodAttributes.Private | MethodAttributes.NewSlot | MethodAttributes.Final;
        else
            attrs |= MethodAttributes.Public;

        var stub = new MethodDefinition(name, attrs, mod.TypeSystem.Void);
        foreach (var gp in source.GenericParameters)
            stub.GenericParameters.Add(new GenericParameter(gp.Name, stub));

        TypeReference stubRet = mod.ImportReference(SubstituteType(source.ReturnType, ownerGit, stub, td), stub);
        stub.ReturnType = stubRet;

        var stubParamTypes = new List<TypeReference>(source.Parameters.Count);
        foreach (var p in source.Parameters)
        {
            var pt = SubstituteType(p.ParameterType, ownerGit, stub, td);
            var importedPt = mod.ImportReference(pt, stub);
            stubParamTypes.Add(importedPt);
            stub.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes & ~(ParameterAttributes.HasDefault | ParameterAttributes.Optional), importedPt));
        }

        if (isExplicitOverride && ifaceRef != null)
        {
            var importedIface = mod.ImportReference(ifaceRef, td);
            var overrideRef = new MethodReference(source.Name, mod.TypeSystem.Void, importedIface)
            {
                HasThis = true,
            };
            foreach (var gp in source.GenericParameters)
                overrideRef.GenericParameters.Add(new GenericParameter(gp.Name, overrideRef));

            overrideRef.ReturnType = RebindMethodGenericParameters(stubRet, stub, overrideRef);
            for (int i = 0; i < source.Parameters.Count; i++)
            {
                var p = source.Parameters[i];
                overrideRef.Parameters.Add(new ParameterDefinition(
                    p.Name,
                    p.Attributes,
                    RebindMethodGenericParameters(stubParamTypes[i], stub, overrideRef)));
            }
            stub.Overrides.Add(overrideRef);
        }

        var il = stub.Body.GetILProcessor();
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Throw);
        td.Methods.Add(stub);
    }

    static TypeReference RebindMethodGenericParameters(TypeReference tr, MethodDefinition fromMethod, MethodReference toMethod)
    {
        if (tr is GenericParameter gp && gp.Type == GenericParameterType.Method && gp.Owner == fromMethod && gp.Position < toMethod.GenericParameters.Count)
            return toMethod.GenericParameters[gp.Position];
        if (tr is ByReferenceType br)
            return new ByReferenceType(RebindMethodGenericParameters(br.ElementType, fromMethod, toMethod));
        if (tr is PointerType ptr)
            return new PointerType(RebindMethodGenericParameters(ptr.ElementType, fromMethod, toMethod));
        if (tr is ArrayType arr)
            return new ArrayType(RebindMethodGenericParameters(arr.ElementType, fromMethod, toMethod), arr.Rank);
        if (tr is GenericInstanceType git)
        {
            var clone = new GenericInstanceType(git.ElementType);
            foreach (var arg in git.GenericArguments)
                clone.GenericArguments.Add(RebindMethodGenericParameters(arg, fromMethod, toMethod));
            return clone;
        }
        return tr;
    }

    static TypeReference SubstituteType(
        TypeReference tr,
        GenericInstanceType? ownerGit,
        IGenericParameterProvider? methodOwner,
        TypeDefinition targetTd)
    {
        if (tr is GenericParameter gp)
        {
            if (gp.Type == GenericParameterType.Type)
            {
                if (ownerGit != null && gp.Position < ownerGit.GenericArguments.Count)
                    return SubstituteType(ownerGit.GenericArguments[gp.Position], null, methodOwner, targetTd);
                if (gp.Position < targetTd.GenericParameters.Count)
                    return targetTd.GenericParameters[gp.Position];
            }
            if (gp.Type == GenericParameterType.Method && methodOwner != null && gp.Position < methodOwner.GenericParameters.Count)
                return methodOwner.GenericParameters[gp.Position];
            return tr;
        }
        if (tr is ByReferenceType br)
            return new ByReferenceType(SubstituteType(br.ElementType, ownerGit, methodOwner, targetTd));
        if (tr is PointerType ptr)
            return new PointerType(SubstituteType(ptr.ElementType, ownerGit, methodOwner, targetTd));
        if (tr is ArrayType arr)
            return new ArrayType(SubstituteType(arr.ElementType, ownerGit, methodOwner, targetTd), arr.Rank);
        if (tr is GenericInstanceType git)
        {
            var clone = new GenericInstanceType(git.ElementType);
            foreach (var arg in git.GenericArguments)
                clone.GenericArguments.Add(SubstituteType(arg, ownerGit, methodOwner, targetTd));
            return clone;
        }
        return tr;
    }

    sealed class InMemoryStubResolver : DefaultAssemblyResolver
    {
        readonly Il2CppWorkspace _ws;
        readonly Dictionary<string, byte[]> _built;
        readonly Dictionary<string, AssemblyDefinition> _cache = new(StringComparer.OrdinalIgnoreCase);

        public InMemoryStubResolver(Il2CppWorkspace ws, Dictionary<string, byte[]> built)
        {
            _ws = ws;
            _built = built;
            string? runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            if (!string.IsNullOrEmpty(runtimeDir))
                AddSearchDirectory(runtimeDir);
        }

        public override AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters)
        {
            string stem = name.Name;
            if (_cache.TryGetValue(stem, out var cached))
                return cached;

            string imageName = stem.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? stem : stem + ".dll";
            if (_built.TryGetValue(imageName, out var pe))
            {
                var asm = ModuleDefinition.ReadModule(new MemoryStream(pe), new ReaderParameters { AssemblyResolver = this }).Assembly;
                _cache[stem] = asm;
                return asm;
            }

            int imgIdx = _ws.Stubs.FindImage(imageName);
            if (imgIdx >= 0)
            {
                byte[]? raw = _ws.Stubs.Write(_ws.Stubs.GetModule(imgIdx));
                if (raw != null && raw.Length > 0)
                {
                    var asm = ModuleDefinition.ReadModule(new MemoryStream(raw), new ReaderParameters { AssemblyResolver = this }).Assembly;
                    _cache[stem] = asm;
                    return asm;
                }
            }

            return base.Resolve(name, parameters);
        }

        protected override void Dispose(bool disposing)
        {
            foreach (var a in _cache.Values)
                a.Dispose();
            _cache.Clear();
            base.Dispose(disposing);
        }
    }
}
