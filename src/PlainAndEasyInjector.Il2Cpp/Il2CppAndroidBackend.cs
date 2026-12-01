using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Metadata;
using Il2CppStudio.Core.Registration;
using Il2CppStudio.Core.Workspace;
using PlainAndEasyInjector.Il2Cpp.Runtime;
using StudioTypeEnum = Il2CppStudio.Core.Registration.Il2CppTypeEnum;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Auto-registers the Android IL2CPP backend with <see cref="Patcher"/>.</summary>
public static class Il2CppBackendRegistration
{
    static int _registered;

    [ModuleInitializer]
    internal static void OnModuleInit() => EnsureRegistered();

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
            Patcher.RegisterBackend(new Il2CppAndroidBackendFactory());
    }
}

/// <summary>Optional path and deployment overrides for Android IL2CPP packaging via <see cref="Patcher.Save"/> / <see cref="Patcher.Install"/>.</summary>
public static class Il2CppAndroidOptions
{
    public static string? NativeBuildDir { get; set; }
    public static string? ShadowHookSoPath { get; set; }
    public static string? CoreClrRuntimeDir { get; set; }
    public static string? RuntimeDllPath { get; set; }
    public static string? KeystorePath { get; set; }
    public static string? StubsDir { get; set; }
    public static string? AdbPath { get; set; }
    public static string? AdbDeviceSerial { get; set; }
    public static string? InstallApkPath { get; set; }
}

internal sealed class Il2CppAndroidBackendFactory : IPatcherBackendFactory
{
    public bool CanOpen(string path) => ApkInputWorkspace.CanOpen(path);

    public IPatcherBackend Open(string path) => new Il2CppAndroidBackend(path);
}

internal sealed class Il2CppAndroidBackend : IPatcherBackend
{
    readonly ApkInputWorkspace _inputWorkspace;
    readonly string _originalInputPath;
    readonly string _inputDir;
    readonly Il2CppWorkspace _ws;
    readonly HookManifest _manifest = new();
    readonly List<string> _modAssemblyPaths = new();
    readonly HashSet<string> _trackedModAsmSet = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, Assembly> _stubRuntimeCache = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<int, string> _metadataStringOverrides = new();
    readonly Func<AssemblyLoadContext, AssemblyName, Assembly?> _resolvingHandler;
    Dictionary<int, HashSet<int>>? _stringLiteralRefMap;
    Dictionary<int, int>? _literalSlotCounts;

    public Il2CppAndroidBackend(string inputPath)
    {
        _inputWorkspace = ApkInputWorkspace.Open(inputPath);
        _originalInputPath = _inputWorkspace.OriginalPath;
        _inputDir = _inputWorkspace.ExtractedDir;

        try
        {
            _ws = Il2CppWorkspace.Load(_inputDir, new DiagnosticCollector());
            if (_ws.AddressMap is null)
                throw new InvalidOperationException($"Failed to resolve IL2CPP AddressMap from '{_originalInputPath}'.");

            _resolvingHandler = ResolveStubAssembly;
            AssemblyLoadContext.Default.Resolving += _resolvingHandler;
        }
        catch
        {
            _ws?.Dispose();
            _inputWorkspace.Dispose();
            throw;
        }
    }

    Assembly? ResolveStubAssembly(AssemblyLoadContext ctx, AssemblyName name)
    {
        string simple = name.Name ?? "";
        if (string.IsNullOrEmpty(simple) || Il2CppStubGenerator.IsFrameworkAssemblyName(simple))
            return null;

        lock (_stubRuntimeCache)
        {
            if (_stubRuntimeCache.TryGetValue(simple, out var cached))
                return cached;

            if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.StubsDir))
            {
                string diskStub = Path.Combine(Il2CppAndroidOptions.StubsDir, simple + ".dll");
                if (File.Exists(diskStub))
                    return _stubRuntimeCache[simple] = ctx.LoadFromAssemblyPath(diskStub);
            }

            byte[]? bytes = Il2CppStubGenerator.BuildSingleNormalizedStub(_ws, simple);
            if (bytes != null)
                return _stubRuntimeCache[simple] = ctx.LoadFromStream(new MemoryStream(bytes));
        }
        return null;
    }

    public void AddHook(HookRegistration request)
    {
        TypeModel type = ResolveTargetType(request.TargetClrType, request.TargetTypeName);
        MethodModel method = ResolveMethod(
            type,
            request.MethodName,
            request.ExplicitArgTypeNames,
            request.HookArgTypes,
            request.HookReturnType,
            request.AllowVoidForBool,
            request.ArgMode);

        ulong va = _ws.AddressMap!.GetMethodVa(method.Index);
        ulong rva = _ws.AddressMap.GetMethodRva(method.Index);
        if (rva == 0)
            throw new InvalidOperationException($"Method '{type.FullName}.{method.Name}' has no native code RVA (stripped or abstract).");

        var candidates = _ws.AddressMap.CandidatesAt(va);
        bool isFolded = candidates.Count > 1;
        if (isFolded)
            Console.WriteLine($"[PlainAndEasyInjector] Warning: {type.FullName}.{method.Name} (RVA 0x{rva:X}) is ICF-folded with {candidates.Count - 1} other method(s); MethodInfo filter enabled.");
        else
            Console.WriteLine($"[PlainAndEasyInjector] Resolved {type.FullName}.{method.Name} -> RVA 0x{rva:X}, token=0x{method.Token:X8}");

        ValidateBeforeAfterRules(type, method, request);
        var (hookAsmPath, hookMethod, singletonField) = PrepareDelegate(request.HookDelegate);

        var paramSpecs = BuildParamSpecs(method);
        var (retTypeName, retKind) = DescribeType(method.ReturnTypeIndex, out _);

        _manifest.Hooks.Add(new HookEntry
        {
            Assembly = type.ImageName,
            Namespace = type.Namespace,
            TypeName = RelativeTypeName(type),
            MethodName = method.Name,
            MethodToken = method.Token,
            ParamCount = method.ParameterNames.Count,
            Parameters = paramSpecs,
            ReturnType = retTypeName,
            ReturnKind = retKind,
            IsStatic = method.IsStatic,
            Rva = rva,
            IsFolded = isFolded,
            Kind = request.IsBefore ? "Before" : "After",
            ArgMode = request.ArgMode.ToString(),
            HasSelf = request.HasSelf,
            ReturnsValue = request.ReturnsValue,
            HookAssembly = Path.GetFileName(hookAsmPath),
            HookType = hookMethod.DeclaringType!.FullName!,
            HookMethod = hookMethod.Name,
            HookMethodToken = (uint)hookMethod.MetadataToken,
            SingletonField = singletonField,
        });
    }

    public int SetStringInMethod(StringLiteralPatchRegistration request)
    {
        TypeModel type = ResolveTargetType(request.TargetClrType, request.TargetTypeName);
        MethodModel method = ResolveMethod(
            type,
            request.MethodName,
            request.ExplicitArgTypeNames,
            hookArgTypes: null,
            hookReturnType: null,
            allowVoidForBool: false,
            argMode: null);

        var bodyList = Arm64StringLiteralScanner.GetTargetBodies(_ws, type, method);
        var bodyIndexSet = new HashSet<int>(bodyList.Select(b => b.Index));
        var ownerByMethodIndex = BuildBodyOwnerLookup(type, bodyList);

        var allScanned = new List<StringLiteralOccurrence>();
        foreach (var body in bodyList)
            allScanned.AddRange(Arm64StringLiteralScanner.ScanMethod(_ws, body));

        string EffectiveText(StringLiteralOccurrence occ)
        {
            var existingOv = _manifest.StringSlotOverrides.FirstOrDefault(
                o => o.MethodToken == ownerByMethodIndex[occ.MethodIndex].Method.Token &&
                     o.MethodRva == occ.MethodRva &&
                     o.SlotRva == occ.SlotRva);
            if (existingOv != null)
                return existingOv.ReplacementText;
            if (_metadataStringOverrides.TryGetValue(occ.StringLiteralIndex, out string? tier1))
                return tier1;
            return occ.Value;
        }

        var found = new List<StringLiteralOccurrence>();
        foreach (var occ in allScanned)
        {
            if (string.Equals(EffectiveText(occ), request.From, StringComparison.Ordinal))
                found.Add(occ);
        }

        if (found.Count == 0)
        {
            var present = allScanned.Select(occ => $"\"{EffectiveText(occ)}\"").Distinct(StringComparer.Ordinal).Take(30).ToList();
            throw new InvalidOperationException(
                $"\"{request.From}\" not found in {type.Name}.{method.Name}. " +
                (present.Count == 0 ? "It has no string literals." : $"Its string literals: {string.Join(", ", present)}"));
        }

        List<StringLiteralOccurrence> chosen = request.Which switch
        {
            Occurrence.First => new List<StringLiteralOccurrence> { found[0] },
            Occurrence.Last => new List<StringLiteralOccurrence> { found[^1] },
            Occurrence.Specific => request.Positions.Select(p =>
                p <= found.Count
                    ? found[p - 1]
                    : throw new ArgumentOutOfRangeException(
                        nameof(request),
                        $"You asked for match #{p} of \"{request.From}\", but {type.Name}.{method.Name} only has {found.Count}.")).ToList(),
            _ => found
        };

        _stringLiteralRefMap ??= Arm64StringLiteralScanner.BuildStringLiteralReferenceMap(_ws);
        _literalSlotCounts ??= Arm64StringLiteralScanner.BuildLiteralSlotCounts(_ws);

        var chosenByLit = chosen.GroupBy(o => o.StringLiteralIndex);
        foreach (var group in chosenByLit)
        {
            int litIdx = group.Key;
            var chosenInLit = group.ToList();
            bool hasExistingTier2 = _manifest.StringSlotOverrides.Any(o => o.StringLiteralIndex == litIdx);
            bool allMethodRefsInBodies = _stringLiteralRefMap.TryGetValue(litIdx, out var refMethods)
                && refMethods.All(mIdx => bodyIndexSet.Contains(mIdx));
            int totalScannedForLit = allScanned.Count(o => o.StringLiteralIndex == litIdx);
            bool allScannedOccurrencesChosen = chosenInLit.Count == totalScannedForLit;
            int totalSlotsForLit = _literalSlotCounts.TryGetValue(litIdx, out int sc) ? sc : 1;
            int chosenDistinctSlots = chosenInLit.Select(o => o.SlotRva).Distinct().Count();
            bool noUnaccountedSlots = totalSlotsForLit <= chosenDistinctSlots;

            if (!hasExistingTier2 && allMethodRefsInBodies && allScannedOccurrencesChosen && noUnaccountedSlots)
            {
                _metadataStringOverrides[litIdx] = request.To;
                Console.WriteLine(
                    $"[PlainAndEasyInjector] SetStringInMethod Tier 1 (global-metadata.dat) in {type.FullName}.{method.Name}: " +
                    $"literal[{litIdx}] \"{request.From}\" -> \"{request.To}\" ({chosenInLit.Count} occurrence(s)).");
            }
            else
            {
                foreach (var bodyGroup in chosenInLit.GroupBy(o => (o.MethodIndex, o.SlotRva)))
                {
                    var sample = bodyGroup.First();
                    int totalSameSlotInBody = allScanned.Count(o => o.MethodIndex == sample.MethodIndex && o.SlotRva == sample.SlotRva);
                    if (bodyGroup.Count() < totalSameSlotInBody)
                    {
                        Console.WriteLine(
                            $"[PlainAndEasyInjector] Warning: {ownerByMethodIndex[sample.MethodIndex].Type.FullName}.{ownerByMethodIndex[sample.MethodIndex].Method.Name} " +
                            $"shares metadata slot RVA 0x{sample.SlotRva:X} across {totalSameSlotInBody} loads; all loads of that slot inside this method will use \"{request.To}\".");
                    }

                    var (ownerType, bodyMethod) = ownerByMethodIndex[sample.MethodIndex];
                    UpsertTier2SlotOverride(ownerType, bodyMethod, sample, request.To);
                }
            }
        }

        return chosen.Count;
    }

    static Dictionary<int, (TypeModel Type, MethodModel Method)> BuildBodyOwnerLookup(TypeModel declaringType, List<MethodModel> bodies)
    {
        var result = new Dictionary<int, (TypeModel, MethodModel)>();
        var bodySet = new HashSet<int>(bodies.Select(b => b.Index));
        foreach (var m in declaringType.Methods)
        {
            if (bodySet.Contains(m.Index))
                result[m.Index] = (declaringType, m);
        }
        foreach (var nested in declaringType.NestedTypes)
        {
            foreach (var m in nested.Methods)
            {
                if (bodySet.Contains(m.Index))
                    result[m.Index] = (nested, m);
            }
        }
        return result;
    }

    void UpsertTier2SlotOverride(TypeModel ownerType, MethodModel bodyMethod, StringLiteralOccurrence sample, string replacementText)
    {
        ulong methodVa = _ws.AddressMap!.GetMethodVa(bodyMethod.Index);
        bool isFolded = _ws.AddressMap.CandidatesAt(methodVa).Count > 1;
        var existing = _manifest.StringSlotOverrides.FirstOrDefault(
            o => o.MethodToken == bodyMethod.Token &&
                 o.MethodRva == sample.MethodRva &&
                 o.SlotRva == sample.SlotRva);
        if (existing != null)
        {
            existing.ReplacementText = replacementText;
            Console.WriteLine(
                $"[PlainAndEasyInjector] SetStringInMethod Tier 2 (updated slot guard) in {ownerType.FullName}.{bodyMethod.Name}: " +
                $"slotRva=0x{sample.SlotRva:X} -> \"{replacementText}\".");
            return;
        }

        var paramSpecs = BuildParamSpecs(bodyMethod);
        var (retTypeName, retKind) = DescribeType(bodyMethod.ReturnTypeIndex, out _);
        _manifest.StringSlotOverrides.Add(new StringSlotOverrideEntry
        {
            Assembly = ownerType.ImageName,
            Namespace = ownerType.Namespace,
            TypeName = RelativeTypeName(ownerType),
            MethodName = bodyMethod.Name,
            MethodToken = bodyMethod.Token,
            ParamCount = bodyMethod.ParameterNames.Count,
            Parameters = paramSpecs,
            ReturnType = retTypeName,
            ReturnKind = retKind,
            IsStatic = bodyMethod.IsStatic,
            MethodRva = sample.MethodRva,
            IsFolded = isFolded,
            SlotRva = sample.SlotRva,
            StringLiteralIndex = sample.StringLiteralIndex,
            OriginalText = sample.Value,
            ReplacementText = replacementText,
        });

        Console.WriteLine(
            $"[PlainAndEasyInjector] SetStringInMethod Tier 2 (slot guard) in {ownerType.FullName}.{bodyMethod.Name}: " +
            $"methodRva=0x{sample.MethodRva:X}, slotRva=0x{sample.SlotRva:X}, literal[{sample.StringLiteralIndex}] \"{sample.Value}\" -> \"{replacementText}\".");
    }

    public void AddRunAtGameStart(Action hook, string? name)
    {
        var (hookAsmPath, hookMethod, singletonField) = PrepareDelegate(hook);
        string entryName = name ?? $"{hookMethod.DeclaringType?.DeclaringType?.Name ?? "Startup"}.RunAtGameStart{_manifest.StartupHooks.Count + 1}";

        _manifest.StartupHooks.Add(new StartupHookEntry
        {
            Name = entryName,
            HookAssembly = Path.GetFileName(hookAsmPath),
            HookType = hookMethod.DeclaringType!.FullName!,
            HookMethod = hookMethod.Name,
            HookMethodToken = (uint)hookMethod.MetadataToken,
            SingletonField = singletonField,
        });
    }

    public string? Save(string? outputDir, bool copyGameFiles)
    {
        string outApk = ResolveOutputApkPath(outputDir);
        string runtimeDll = ResolveRuntimeDllPath();
        string paeLibDll = ResolvePlainAndEasyInjectorDll(runtimeDll);
        string nativeDir = ResolveNativeBuildDir();
        string shadowhook = ResolveShadowHookSoPath(nativeDir);
        string coreclrDir = ResolveCoreClrRuntimeDir();
        string keystore = Il2CppAndroidOptions.KeystorePath
            ?? Path.Combine(Path.GetDirectoryName(outApk)!, "debug.keystore");

        var (extraModDlls, neededStubImages) = CollectModDependencies();
        var allModDlls = _modAssemblyPaths.Concat(extraModDlls).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        string tempStubDir = Path.Combine(Path.GetTempPath(), "pae-il2cpp-stubs-" + Guid.NewGuid().ToString("N"));
        IReadOnlyList<string> stubDlls = Array.Empty<string>();
        try
        {
            if (neededStubImages.Count > 0)
            {
                stubDlls = Il2CppStubGenerator.GenerateStubs(_ws, tempStubDir, neededStubImages);
            }

            byte[]? patchedMetadataBytes = null;
            if (_metadataStringOverrides.Count > 0)
            {
                string metaPath = Path.Combine(_inputDir, "assets", "bin", "Data", "Managed", "Metadata", "global-metadata.dat");
                byte[] rawMeta = File.ReadAllBytes(metaPath);
                patchedMetadataBytes = GlobalMetadataPatcher.PatchStringLiterals(rawMeta, _metadataStringOverrides);
            }

            var packOpts = new AndroidPackOptions(
                InputDirectory: _inputDir,
                OutputApkPath: outApk,
                NativeBuildDir: nativeDir,
                ShadowHookSoPath: shadowhook,
                CoreClrRuntimeDir: coreclrDir,
                RuntimeDllPath: runtimeDll,
                ModDllPaths: allModDlls,
                KeystorePath: keystore,
                Hooks: Array.Empty<HookSpec>(),
                PrebuiltManifest: _manifest,
                ExtraRuntimeDllPaths: new[] { paeLibDll },
                StubDllPaths: stubDlls,
                PatchedMetadataBytes: patchedMetadataBytes);

            AndroidApkPackager.Pack(packOpts);
            return outApk;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempStubDir))
                    Directory.Delete(tempStubDir, recursive: true);
            }
            catch
            {
                // Best effort cleanup.
            }
        }
    }

    public bool Install()
    {
        string? apkPath = Save(Il2CppAndroidOptions.InstallApkPath, copyGameFiles: false);
        if (string.IsNullOrEmpty(apkPath))
            return false;

        string manifestPath = Path.Combine(_inputDir, "AndroidManifest.xml");
        string? packageName = File.Exists(manifestPath)
            ? AxmlManifestCleaner.TryReadPackageName(File.ReadAllBytes(manifestPath))
            : null;

        AdbDeployer.Deploy(
            apkPath,
            packageName,
            metadataPatched: _metadataStringOverrides.Count > 0,
            adbPath: Il2CppAndroidOptions.AdbPath,
            deviceSerial: Il2CppAndroidOptions.AdbDeviceSerial);
        return true;
    }

    public void Dispose()
    {
        AssemblyLoadContext.Default.Resolving -= _resolvingHandler;
        _ws.Dispose();
        _inputWorkspace.Dispose();
    }

    string ResolveOutputApkPath(string? outputDir)
    {
        if (!string.IsNullOrWhiteSpace(outputDir) && outputDir.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(outputDir);

        string trimmed = _originalInputPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string parent = Path.GetDirectoryName(trimmed) ?? Environment.CurrentDirectory;
        string name = _inputWorkspace.InputKind == "apk"
            ? Path.GetFileNameWithoutExtension(trimmed)
            : Path.GetFileName(trimmed);
        string dir = string.IsNullOrWhiteSpace(outputDir) ? parent : Path.GetFullPath(outputDir);
        return Path.Combine(dir, $"{name}_patched.apk");
    }

    static string RelativeTypeName(TypeModel t)
    {
        if (t.DeclaringType == null) return t.Name;
        var stack = new Stack<string>();
        for (TypeModel? cur = t; cur != null; cur = cur.DeclaringType)
            stack.Push(cur.Name);
        return string.Join("+", stack);
    }

    TypeModel ResolveTargetType(Type? targetClrType, string? targetTypeName)
    {
        if (targetClrType != null)
        {
            Type clr = targetClrType;
            string asmStem = clr.Assembly.GetName().Name ?? "";
            string wantedFull = (clr.FullName ?? clr.Name).Replace('/', '+');

            TypeModel? hit = _ws.Model.Types.FirstOrDefault(t =>
                (string.Equals(Path.GetFileNameWithoutExtension(t.ImageName), asmStem, StringComparison.OrdinalIgnoreCase) ||
                 (asmStem.StartsWith("System.", StringComparison.Ordinal) && t.ImageName.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase))) &&
                string.Equals(t.FullName, wantedFull, StringComparison.Ordinal));

            hit ??= _ws.Model.Types.FirstOrDefault(t => string.Equals(t.FullName, wantedFull, StringComparison.Ordinal));
            return hit ?? throw new InvalidOperationException($"Type '{clr.FullName}' not found in IL2CPP metadata.");
        }

        string targetName = (targetTypeName ?? "").Replace('/', '+');
        var matches = _ws.Model.Types.Where(t => string.Equals(t.FullName, targetName, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1)
            return matches.FirstOrDefault(t => !Il2CppStubGenerator.IsFrameworkAssemblyName(t.ImageName)) ?? matches[0];

        throw new InvalidOperationException($"Type '{targetTypeName}' not found in IL2CPP metadata.");
    }

    MethodModel ResolveMethod(
        TypeModel type,
        string methodName,
        string[]? explicitArgTypeNames,
        Type[]? hookArgTypes,
        Type? hookReturnType,
        bool allowVoidForBool,
        HookArgMode? argMode)
    {
        var all = type.Methods.Where(m => m.Name == methodName).ToList();
        if (all.Count == 0)
            throw new InvalidOperationException($"No method '{methodName}' on {type.FullName}.");

        var hits = all;
        string[]? wanted = explicitArgTypeNames
            ?? (hookArgTypes is { Length: > 0 } ? hookArgTypes.Select(ClrFullName).ToArray() : null);

        if (wanted != null)
        {
            var exact = hits.Where(m => MethodParamNames(m, loose: false).SequenceEqual(wanted)).ToList();
            hits = exact.Count > 0
                ? exact
                : hits.Where(m => MethodParamNames(m, loose: true).SequenceEqual(wanted.Select(LooseName))).ToList();
        }

        if (hits.Count > 1 && hookReturnType != null)
        {
            if (allowVoidForBool && hookReturnType == typeof(bool))
            {
                var exactBool = hits.Where(m => DescribeType(m.ReturnTypeIndex, out _).FullName == "System.Boolean").ToList();
                hits = exactBool.Count == 1
                    ? exactBool
                    : hits.Where(m => DescribeType(m.ReturnTypeIndex, out _).FullName is "System.Void" or "System.Boolean").ToList();
            }
            else
            {
                string wantRet = ClrFullName(hookReturnType);
                hits = hits.Where(m => DescribeType(m.ReturnTypeIndex, out _).FullName == wantRet).ToList();
            }
        }

        if (hits.Count == 1)
        {
            if (argMode is HookArgMode.ByValue or HookArgMode.ByRef && hookArgTypes != null)
            {
                var actual = MethodParamNames(hits[0], loose: true).ToArray();
                var declared = hookArgTypes.Select(t => LooseName(ClrFullName(t))).ToArray();
                if (!actual.SequenceEqual(declared))
                    throw new InvalidOperationException($"Your hook's argument types don't match {FormatSig(hits[0])}.");
            }
            return hits[0];
        }

        string available = string.Join("\n  ", all.Select(FormatSig));
        throw new InvalidOperationException(hits.Count == 0
            ? $"No overload of '{methodName}' on {type.FullName} matches. Available:\n  {available}"
            : $"Still ambiguous: '{methodName}' on {type.FullName} has multiple matching overloads. Available:\n  {available}");
    }

    void ValidateBeforeAfterRules(TypeModel type, MethodModel method, HookRegistration req)
    {
        if (!method.IsStatic && type.Raw.IsValueType)
            throw new NotSupportedException($"{type.FullName}.{method.Name} belongs to a struct and instance hooks on value types are not supported.");

        if (!req.ReturnsValue) return;
        bool isVoid = method.ReturnTypeIndex >= 0 &&
            _ws.Registration is { } r &&
            r.TryGetType(method.ReturnTypeIndex, out var tr) &&
            tr.Type == StudioTypeEnum.Void;
        if (req.IsBefore)
        {
            if (method.Name == ".ctor")
                throw new InvalidOperationException($"AddBeforeRun with a return value cannot be used on constructor {type.Name}.{method.Name}.");
            if (isVoid && req.HookReturnType != typeof(bool))
                throw new InvalidOperationException($"{type.Name}.{method.Name} returns void, so AddBeforeRun with return value must return bool.");
        }
        else if (isVoid)
        {
            throw new InvalidOperationException($"{type.Name}.{method.Name} returns void; use the AddAfterRun overload without a return value.");
        }
    }

    (string AsmPath, MethodInfo Method, string? SingletonField) PrepareDelegate(Delegate d)
    {
        var mi = d.Method;
        if (mi.IsGenericMethod || mi.DeclaringType!.IsGenericType)
            throw new NotSupportedException("Hooks can't be generic methods.");

        string? singletonField = null;
        if (!mi.IsStatic)
        {
            object? instance = d.Target;
            Type? tt = instance?.GetType();
            FieldInfo? field = tt?.GetField("<>9", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            bool isPlainLambda = tt != null
                && tt.GetCustomAttribute<CompilerGeneratedAttribute>() != null
                && tt.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic).Length == 0
                && field != null && ReferenceEquals(field.GetValue(null), instance);

            if (!isPlainLambda)
                throw new InvalidOperationException(
                    "This hook captures variables or 'this'. The patched APK runs without your patcher, so there is nothing to capture. " +
                    "Use constants, static fields, or a static method instead.");

            singletonField = field!.Name;
        }

        string asmPath = mi.DeclaringType!.Assembly.Location;
        if (string.IsNullOrEmpty(asmPath) || !File.Exists(asmPath))
            throw new InvalidOperationException($"Hook assembly '{mi.DeclaringType.Assembly.GetName().Name}' must be on disk.");

        if (_trackedModAsmSet.Add(asmPath))
            _modAssemblyPaths.Add(asmPath);

        return (asmPath, mi, singletonField);
    }

    List<ParamSpec> BuildParamSpecs(MethodModel method)
    {
        var result = new List<ParamSpec>(method.ParameterTypeIndices.Count);
        for (int i = 0; i < method.ParameterTypeIndices.Count; i++)
        {
            int ti = method.ParameterTypeIndices[i];
            var (fullName, elementKind) = DescribeType(ti, out bool isByRef);
            bool isOut = false;
            bool isReadOnly = false;
            if (isByRef && _ws.Registration is { } reg && reg.TryGetType(ti, out var tr))
            {
                const ushort ParamOut = 0x0002;
                const ushort ParamIn = 0x0001;
                isOut = (tr.Attrs & ParamOut) != 0 && (tr.Attrs & ParamIn) == 0;
            }
            string pName = i < method.ParameterNames.Count && !string.IsNullOrEmpty(method.ParameterNames[i])
                ? method.ParameterNames[i]
                : "arg" + i;

            result.Add(new ParamSpec
            {
                Name = pName,
                TypeName = fullName,
                AbiKind = isByRef ? Il2CppAbiKind.ByRef : elementKind,
                ElementKind = elementKind,
                IsByRef = isByRef,
                IsOut = isOut,
                IsReadOnly = isReadOnly,
            });
        }
        return result;
    }

    IEnumerable<string> MethodParamNames(MethodModel m, bool loose)
    {
        foreach (int ti in m.ParameterTypeIndices)
        {
            var (fullName, _) = DescribeType(ti, out _);
            yield return loose ? LooseName(fullName) : fullName;
        }
    }

    string FormatSig(MethodModel m)
    {
        var (retName, _) = DescribeType(m.ReturnTypeIndex, out _);
        return $"{retName} {m.Name}({string.Join(", ", MethodParamNames(m, loose: false))})";
    }

    (string FullName, Il2CppAbiKind ElementKind) DescribeType(int typeIndex, out bool isByRef)
    {
        isByRef = false;
        if (_ws.Registration is not { } reg || !reg.TryGetType(typeIndex, out var t))
            return ("System.Object", Il2CppAbiKind.Object);

        isByRef = t.ByRef;
        string coreName = FormatRecordFullName(reg, t, depth: 0);
        string fullName = isByRef ? coreName + "&" : coreName;
        Il2CppAbiKind kind = MapRecordToAbiKind(reg, t);
        return (fullName, kind);
    }

    string FormatRecordFullName(Il2CppRegistration reg, Il2CppTypeRecord t, int depth)
    {
        if (depth > 16) return "System.Object";
        switch (t.Type)
        {
            case StudioTypeEnum.Void: return "System.Void";
            case StudioTypeEnum.Boolean: return "System.Boolean";
            case StudioTypeEnum.Char: return "System.Char";
            case StudioTypeEnum.I1: return "System.SByte";
            case StudioTypeEnum.U1: return "System.Byte";
            case StudioTypeEnum.I2: return "System.Int16";
            case StudioTypeEnum.U2: return "System.UInt16";
            case StudioTypeEnum.I4: return "System.Int32";
            case StudioTypeEnum.U4: return "System.UInt32";
            case StudioTypeEnum.I8: return "System.Int64";
            case StudioTypeEnum.U8: return "System.UInt64";
            case StudioTypeEnum.R4: return "System.Single";
            case StudioTypeEnum.R8: return "System.Double";
            case StudioTypeEnum.String: return "System.String";
            case StudioTypeEnum.Object: return "System.Object";
            case StudioTypeEnum.I: return "System.IntPtr";
            case StudioTypeEnum.U: return "System.UIntPtr";
            case StudioTypeEnum.Ptr: return FormatRecordFullName(reg, reg.GetTypeAt(t.Data), depth + 1) + "*";
            case StudioTypeEnum.SzArray: return FormatRecordFullName(reg, reg.GetTypeAt(t.Data), depth + 1) + "[]";
            case StudioTypeEnum.Class:
            case StudioTypeEnum.ValueType:
                int tdIdx = _ws.Names.ResolveTypeDefIndex(t);
                return (uint)tdIdx < (uint)_ws.Model.Types.Count ? _ws.Model.Types[tdIdx].FullName : "System.Object";
            case StudioTypeEnum.GenericInst:
                var gc = reg.ReadGenericClass(t.Data);
                var def = reg.GetTypeAt(gc.TypeVa);
                var inst = reg.ReadGenericInst(gc.ClassInstVa);
                string defName = FormatRecordFullName(reg, def, depth + 1);
                return $"{defName}<{string.Join(",", inst.TypeArgVas.Select(a => FormatRecordFullName(reg, reg.GetTypeAt(a), depth + 1)))}>";
            default:
                return "System.Object";
        }
    }

    Il2CppAbiKind MapRecordToAbiKind(Il2CppRegistration reg, Il2CppTypeRecord t)
    {
        switch (t.Type)
        {
            case StudioTypeEnum.Void: return Il2CppAbiKind.Void;
            case StudioTypeEnum.Boolean: return Il2CppAbiKind.Bool;
            case StudioTypeEnum.Char: return Il2CppAbiKind.Char;
            case StudioTypeEnum.I1: return Il2CppAbiKind.I1;
            case StudioTypeEnum.U1: return Il2CppAbiKind.U1;
            case StudioTypeEnum.I2: return Il2CppAbiKind.I2;
            case StudioTypeEnum.U2: return Il2CppAbiKind.U2;
            case StudioTypeEnum.I4: return Il2CppAbiKind.I4;
            case StudioTypeEnum.U4: return Il2CppAbiKind.U4;
            case StudioTypeEnum.I8: return Il2CppAbiKind.I8;
            case StudioTypeEnum.U8: return Il2CppAbiKind.U8;
            case StudioTypeEnum.R4: return Il2CppAbiKind.R4;
            case StudioTypeEnum.R8: return Il2CppAbiKind.R8;
            case StudioTypeEnum.I:
            case StudioTypeEnum.Ptr:
            case StudioTypeEnum.FnPtr:
                return Il2CppAbiKind.IntPtr;
            case StudioTypeEnum.U: return Il2CppAbiKind.UIntPtr;
            case StudioTypeEnum.String: return Il2CppAbiKind.String;
            case StudioTypeEnum.ValueType:
                int tdIdx = _ws.Names.ResolveTypeDefIndex(t);
                if ((uint)tdIdx < (uint)_ws.Model.Types.Count && _ws.Model.Types[tdIdx].Raw.IsEnum)
                {
                    var valField = _ws.Model.Types[tdIdx].Fields.FirstOrDefault(f => f.Name == "value__");
                    if (valField != null && reg.TryGetType(valField.TypeIndex, out var underlying))
                        return MapRecordToAbiKind(reg, underlying);
                    return Il2CppAbiKind.I4;
                }
                return Il2CppAbiKind.Object;
            default:
                return Il2CppAbiKind.Object;
        }
    }

    static string ClrFullName(Type t)
    {
        if (t.IsByRef) return ClrFullName(t.GetElementType()!) + "&";
        if (t.IsPointer) return ClrFullName(t.GetElementType()!) + "*";
        if (t.IsArray && t.GetArrayRank() == 1) return ClrFullName(t.GetElementType()!) + "[]";
        if (t.IsGenericType && !t.IsGenericTypeDefinition)
            return ClrFullName(t.GetGenericTypeDefinition()) + "<" + string.Join(",", t.GetGenericArguments().Select(ClrFullName)) + ">";
        return (t.FullName ?? t.Name).Replace('/', '+');
    }

    static string LooseName(string s) => s.EndsWith("&", StringComparison.Ordinal) ? s[..^1] : s;

    (List<string> ExtraModDlls, HashSet<string> NeededStubImages) CollectModDependencies()
    {
        var knownGameImages = new HashSet<string>(_ws.Model.Assemblies.Select(a => a.Name), StringComparer.OrdinalIgnoreCase);
        var neededStubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extraMods = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();

        foreach (string modPath in _modAssemblyPaths)
        {
            var asm = Assembly.LoadFrom(modPath);
            visited.Add(asm.GetName().Name!);
            queue.Enqueue(asm);
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            string curDir = Path.GetDirectoryName(cur.Location) ?? AppContext.BaseDirectory;
            foreach (var r in cur.GetReferencedAssemblies())
            {
                string refName = r.Name!;
                if (Il2CppStubGenerator.IsFrameworkAssemblyName(refName)) continue;
                if (IsBuildOrToolchainAssembly(refName))
                    continue;

                if (knownGameImages.Contains(refName))
                {
                    neededStubs.Add(refName);
                    continue;
                }

                if (!visited.Add(refName)) continue;
                string sibling = Path.Combine(curDir, refName + ".dll");
                if (File.Exists(sibling))
                {
                    extraMods.Add(sibling);
                    try { queue.Enqueue(Assembly.LoadFrom(sibling)); } catch { }
                }
            }
        }

        // Also include stub dependencies of neededStubs so stub types resolve cleanly at runtime.
        var stubQueue = new Queue<string>(neededStubs);
        while (stubQueue.Count > 0)
        {
            string s = stubQueue.Dequeue();
            var model = _ws.Model.Assemblies.FirstOrDefault(a => string.Equals(a.Name, s, StringComparison.OrdinalIgnoreCase));
            if (model == null) continue;
            foreach (string dep in model.References)
            {
                if (Il2CppStubGenerator.IsFrameworkAssemblyName(dep)) continue;
                if (knownGameImages.Contains(dep) && neededStubs.Add(dep))
                    stubQueue.Enqueue(dep);
            }
        }

        return (extraMods, neededStubs);
    }

    static bool IsBuildOrToolchainAssembly(string name) =>
        name.Equals("PlainAndEasyInjector", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("PlainAndEasyInjector.Il2Cpp", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("PlainAndEasyInjector.Il2Cpp.Runtime", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Mono.Cecil", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Il2CppStudio", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("AsmResolver", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("ICSharpCode", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Serilog", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Iced", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("AsmArm64", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("WasmDisassembler", StringComparison.OrdinalIgnoreCase);

    static string ResolveRuntimeDllPath()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.RuntimeDllPath))
            return Il2CppAndroidOptions.RuntimeDllPath;
        if (Environment.GetEnvironmentVariable("PAE_ANDROID_RUNTIME_DLL") is { Length: > 0 } env)
            return env;

        string loc = typeof(HookManifest).Assembly.Location;
        if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
            return loc;

        string sibling = Path.Combine(AppContext.BaseDirectory, "PlainAndEasyInjector.Il2Cpp.Runtime.dll");
        if (File.Exists(sibling)) return sibling;

        throw new FileNotFoundException("Could not locate PlainAndEasyInjector.Il2Cpp.Runtime.dll.");
    }

    static string ResolvePlainAndEasyInjectorDll(string runtimeDll)
    {
        string nextToRuntime = Path.Combine(Path.GetDirectoryName(runtimeDll)!, "PlainAndEasyInjector.dll");
        if (File.Exists(nextToRuntime))
            return nextToRuntime;

        return Patcher.ResolveInGameAssemblyPath(typeof(Patcher).Assembly);
    }

    static string ResolveNativeBuildDir()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.NativeBuildDir))
            return Il2CppAndroidOptions.NativeBuildDir;
        if (Environment.GetEnvironmentVariable("PAE_ANDROID_NATIVE_DIR") is { Length: > 0 } env)
            return env;

        string sibling = Path.Combine(AppContext.BaseDirectory, "native", "arm64-v8a");
        if (Directory.Exists(sibling)) return sibling;

        if (FindUpwards(Path.Combine("native", "pae-android", "build", "arm64-v8a"), isDir: true) is { } repoBuild)
            return repoBuild;

        throw new DirectoryNotFoundException("Could not locate arm64-v8a native build directory (set Il2CppAndroidOptions.NativeBuildDir or PAE_ANDROID_NATIVE_DIR).");
    }

    static string ResolveShadowHookSoPath(string nativeDir)
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.ShadowHookSoPath))
            return Il2CppAndroidOptions.ShadowHookSoPath;
        if (Environment.GetEnvironmentVariable("PAE_SHADOWHOOK_SO") is { Length: > 0 } env)
            return env;

        string nextToNative = Path.Combine(nativeDir, "libshadowhook.so");
        if (File.Exists(nextToNative)) return nextToNative;

        if (FindUpwards(Path.Combine("native", "pae-android", "third_party", "shadowhook", "lib", "arm64-v8a", "libshadowhook.so"), isDir: false) is { } repoSo)
            return repoSo;

        throw new FileNotFoundException("Could not locate libshadowhook.so (set Il2CppAndroidOptions.ShadowHookSoPath or PAE_SHADOWHOOK_SO).");
    }

    static string ResolveCoreClrRuntimeDir()
    {
        if (!string.IsNullOrWhiteSpace(Il2CppAndroidOptions.CoreClrRuntimeDir))
            return Il2CppAndroidOptions.CoreClrRuntimeDir;
        if (Environment.GetEnvironmentVariable("PAE_ANDROID_CORECLR_DIR") is { Length: > 0 } env)
            return env;

        string nugetRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".nuget", "packages", "microsoft.netcore.app.runtime.android-arm64");
        if (Directory.Exists(nugetRoot))
        {
            string? best = Directory.GetDirectories(nugetRoot)
                .OrderByDescending(d => Version.TryParse(Path.GetFileName(d), out var v) ? v : new Version(0, 0))
                .Select(d => Path.Combine(d, "runtimes", "android-arm64"))
                .FirstOrDefault(Directory.Exists);
            if (best != null) return best;
        }

        throw new DirectoryNotFoundException("Could not locate microsoft.netcore.app.runtime.android-arm64 NuGet package directory.");
    }

    static string? FindUpwards(string relativePath, bool isDir)
    {
        var starts = new List<string> { AppContext.BaseDirectory, Environment.CurrentDirectory };
        foreach (var attr in typeof(Il2CppAndroidBackend).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "PaeRepoRoot" && !string.IsNullOrEmpty(attr.Value))
                starts.Add(attr.Value);
        }

        foreach (string start in starts)
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (isDir ? Directory.Exists(candidate) : File.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }
        return null;
    }
}
