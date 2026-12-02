using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using PlainAndEasyInjector.Logging;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

internal sealed record LoadedModManifest(string ModName, string ModDir, string ManifestPath, HookManifest Manifest);

public static class PaeIl2CppBootstrap
{
    // Pin delegates and GCHandles forever so native trampolines never jump to collected stubs.
    static readonly List<object> PinnedObjects = new();
    static readonly Dictionary<string, Assembly> LoadedModAssemblies = new(StringComparer.OrdinalIgnoreCase);
    static readonly List<string> RegisteredModDirs = new();
    static readonly object ModDirGate = new();

    [UnmanagedCallersOnly]
    public static int InitializeNative(IntPtr ctxPtr) => Initialize(ctxPtr);

    public static unsafe int Initialize(IntPtr ctxPtr)
    {
        try
        {
            var bridge = new NativeBridge((PaeNativeBridgeContext*)ctxPtr);
            InstallAssemblyResolver(bridge.PaeDir);
            return InitializeWithResolver(bridge);
        }
        catch (Exception ex)
        {
            PaeAndroidLog.Error($"Bootstrap exception: {ex}");
            return -1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int InitializeWithResolver(NativeBridge bridge)
    {
        ConfigureLogging(bridge.PaeDir);
        PaeAndroidLog.Info($"Managed CoreCLR booted: {RuntimeInformation.FrameworkDescription}, base=0x{bridge.LibIl2CppBase:X}");

        var loadedMods = DiscoverManifests(bridge.PaeDir);
        if (loadedMods.Count == 0)
        {
            PaeAndroidLog.Warn($"No hooks.json found under '{bridge.PaeDir}'.");
            return 0;
        }

        RegisterModDirectories(loadedMods.Select(m => m.ModDir));

        if (bridge.LibIl2CppHandle == IntPtr.Zero || bridge.LibIl2CppBase == IntPtr.Zero)
        {
            PaeAndroidLog.Error("Native bridge did not provide IL2CPP library handle/base.");
            return -2;
        }

        PreloadStubAssemblies(bridge.PaeDir);

        var il2cpp = new Il2CppApi(bridge.LibIl2CppHandle);
        il2cpp.EnsureThreadAttached();
        MemberAccess.Backend = new Il2CppMemberAccessBackend(il2cpp);

        var allHooks = new List<HookEntry>();
        var allOverrides = new List<StringSlotOverrideEntry>();
        var allStartupHooks = new List<StartupHookEntry>();
        foreach (var mod in loadedMods)
        {
            PaeAndroidLog.Info(
                $"Loaded mod manifest '{mod.ModName}' ({mod.Manifest.Hooks.Count} hook(s), " +
                $"{mod.Manifest.StringSlotOverrides.Count} slot guard(s), {mod.Manifest.StartupHooks.Count} startup(s)).");
            allHooks.AddRange(mod.Manifest.Hooks);
            allOverrides.AddRange(mod.Manifest.StringSlotOverrides);
            allStartupHooks.AddRange(mod.Manifest.StartupHooks);
        }

        var groups = GroupTargets(allHooks, allOverrides);
        int installedSlots = 0;

        foreach (var group in groups)
        {
            if (InstallHookSlot(bridge, il2cpp, group))
                installedSlots++;
        }

        PaeAndroidLog.Info(
            $"Loaded {loadedMods.Count} mod(s): installed {allHooks.Count} IL2CPP hook(s) and {allOverrides.Count} string slot override(s) " +
            $"across {installedSlots}/{groups.Count} target(s).");

        RunStartupHooks(bridge.PaeDir, allStartupHooks);
        return 0;
    }

    internal static List<LoadedModManifest> DiscoverManifests(string paeDir)
    {
        var result = new List<LoadedModManifest>();
        string modsRoot = Path.Combine(paeDir, "mods");

        if (Directory.Exists(modsRoot))
        {
            var byFolderName = new Dictionary<string, (string Dir, string JsonPath)>(StringComparer.OrdinalIgnoreCase);
            foreach (string subDir in Directory.EnumerateDirectories(modsRoot, "*", SearchOption.TopDirectoryOnly))
            {
                string hooksPath = Path.Combine(subDir, "hooks.json");
                if (File.Exists(hooksPath))
                {
                    string folder = Path.GetFileName(subDir);
                    byFolderName[folder] = (subDir, hooksPath);
                }
            }

            if (byFolderName.Count > 0)
            {
                var orderedFolders = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                string loadOrderPath = Path.Combine(paeDir, "load_order.txt");
                if (File.Exists(loadOrderPath))
                {
                    foreach (string rawLine in File.ReadAllLines(loadOrderPath))
                    {
                        string trimmed = rawLine.Trim();
                        if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                            continue;
                        if (byFolderName.ContainsKey(trimmed) && seen.Add(trimmed))
                            orderedFolders.Add(trimmed);
                    }
                }

                foreach (string remaining in byFolderName.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                {
                    if (seen.Add(remaining))
                        orderedFolders.Add(remaining);
                }

                foreach (string folder in orderedFolders)
                {
                    var (modDir, hooksPath) = byFolderName[folder];
                    try
                    {
                        var manifest = JsonSerializer.Deserialize<HookManifest>(File.ReadAllText(hooksPath))
                            ?? throw new InvalidDataException($"'{hooksPath}' deserialized to null.");
                        string modName = string.IsNullOrWhiteSpace(manifest.ModName) ? folder : manifest.ModName!;
                        StampManifestOwnership(manifest, modName, modDir);
                        result.Add(new LoadedModManifest(modName, modDir, hooksPath, manifest));
                    }
                    catch (Exception ex)
                    {
                        PaeAndroidLog.Error($"Failed to load mod manifest '{hooksPath}': {ex}");
                    }
                }

                return result;
            }
        }

        string legacyPath = Path.Combine(paeDir, "hooks.json");
        if (File.Exists(legacyPath))
        {
            try
            {
                var manifest = JsonSerializer.Deserialize<HookManifest>(File.ReadAllText(legacyPath))
                    ?? throw new InvalidDataException($"'{legacyPath}' deserialized to null.");
                string modName = string.IsNullOrWhiteSpace(manifest.ModName) ? "Legacy" : manifest.ModName!;
                StampManifestOwnership(manifest, modName, modsRoot);
                result.Add(new LoadedModManifest(modName, modsRoot, legacyPath, manifest));
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Error($"Failed to load legacy manifest '{legacyPath}': {ex}");
            }
        }

        return result;
    }

    static void StampManifestOwnership(HookManifest manifest, string modName, string modDir)
    {
        foreach (var h in manifest.Hooks)
        {
            h.ModName = modName;
            h.ModDir = modDir;
        }
        foreach (var s in manifest.StartupHooks)
        {
            s.ModName = modName;
            s.ModDir = modDir;
        }
    }

    static void RegisterModDirectories(IEnumerable<string> modDirs)
    {
        lock (ModDirGate)
        {
            RegisteredModDirs.Clear();
            foreach (string dir in modDirs)
            {
                if (!string.IsNullOrWhiteSpace(dir) &&
                    Directory.Exists(dir) &&
                    !RegisteredModDirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
                {
                    RegisteredModDirs.Add(dir);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ConfigureLogging(string paeDir)
    {
        PaeLog.SetExternalSink((level, text) =>
        {
            if (level <= LogLevel.Error) PaeAndroidLog.Error(text);
            else if (level == LogLevel.Warning) PaeAndroidLog.Warn(text);
            else PaeAndroidLog.Info(text);
        });

        try
        {
            PaeLog.ConfigureExternal(Path.Combine(paeDir, "ModOutput.log"));
        }
        catch
        {
            PaeLog.ConfigureExternal(null);
        }
    }

    static AssemblyLoadContext HostAlc =>
        AssemblyLoadContext.GetLoadContext(typeof(PaeIl2CppBootstrap).Assembly) ?? AssemblyLoadContext.Default;

    static void InstallAssemblyResolver(string paeDir)
    {
        var hostAlc = HostAlc;
        Assembly? Resolve(AssemblyLoadContext ctx, AssemblyName name)
        {
            if (string.Equals(name.Name, "PlainAndEasyInjector.Il2Cpp.Runtime", StringComparison.OrdinalIgnoreCase))
                return typeof(PaeIl2CppBootstrap).Assembly;

            foreach (var loaded in hostAlc.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }
            if (hostAlc != AssemblyLoadContext.Default)
            {
                foreach (var loaded in AssemblyLoadContext.Default.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }
            }

            string fileName = name.Name + ".dll";
            string[] extraModDirs;
            lock (ModDirGate)
                extraModDirs = RegisteredModDirs.ToArray();

            foreach (string modDir in extraModDirs)
            {
                string modCandidate = Path.Combine(modDir, fileName);
                if (File.Exists(modCandidate))
                    return hostAlc.LoadFromAssemblyPath(modCandidate);
            }

            foreach (string dir in new[] { Path.Combine(paeDir, "mods"), Path.Combine(paeDir, "stubs"), paeDir, Path.Combine(paeDir, "bcl") })
            {
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                    return hostAlc.LoadFromAssemblyPath(candidate);
            }
            return null;
        }

        hostAlc.Resolving += Resolve;
        if (hostAlc != AssemblyLoadContext.Default)
            AssemblyLoadContext.Default.Resolving += Resolve;
    }

    static void PreloadStubAssemblies(string paeDir)
    {
        string stubsDir = Path.Combine(paeDir, "stubs");
        if (!Directory.Exists(stubsDir)) return;

        var hostAlc = HostAlc;
        foreach (string dll in Directory.EnumerateFiles(stubsDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                hostAlc.LoadFromAssemblyPath(dll);
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Warn($"Could not preload stub '{Path.GetFileName(dll)}': {ex.Message}");
            }
        }
    }

    sealed class TargetSlotGroup
    {
        public string Assembly { get; init; } = "";
        public string Namespace { get; init; } = "";
        public string TypeName { get; init; } = "";
        public string MethodName { get; init; } = "";
        public uint MethodToken { get; init; }
        public int ParamCount { get; init; }
        public List<ParamSpec> Parameters { get; init; } = new();
        public string ReturnType { get; init; } = "System.Void";
        public Il2CppAbiKind ReturnKind { get; init; }
        public bool IsStatic { get; init; }
        public ulong Rva { get; init; }
        public bool IsFolded { get; init; }
        public List<HookEntry> Hooks { get; } = new();
        public List<StringSlotOverrideEntry> SlotOverrides { get; } = new();
    }

    static List<TargetSlotGroup> GroupTargets(List<HookEntry> hooks, List<StringSlotOverrideEntry> overrides)
    {
        var result = new List<TargetSlotGroup>();
        var byKey = new Dictionary<(ulong Rva, uint Token, string Assembly, string Namespace, string TypeName, string MethodName, int ParamCount), TargetSlotGroup>();

        foreach (var h in hooks)
        {
            var key = (h.Rva, h.MethodToken, h.Assembly, h.Namespace, h.TypeName, h.MethodName, h.ParamCount);
            if (!byKey.TryGetValue(key, out var group))
            {
                group = new TargetSlotGroup
                {
                    Assembly = h.Assembly,
                    Namespace = h.Namespace,
                    TypeName = h.TypeName,
                    MethodName = h.MethodName,
                    MethodToken = h.MethodToken,
                    ParamCount = h.ParamCount,
                    Parameters = h.Parameters,
                    ReturnType = h.ReturnType,
                    ReturnKind = h.ReturnKind,
                    IsStatic = h.IsStatic,
                    Rva = h.Rva,
                    IsFolded = h.IsFolded,
                };
                byKey[key] = group;
                result.Add(group);
            }
            group.Hooks.Add(h);
        }

        foreach (var ov in overrides)
        {
            var key = (ov.MethodRva, ov.MethodToken, ov.Assembly, ov.Namespace, ov.TypeName, ov.MethodName, ov.ParamCount);
            if (!byKey.TryGetValue(key, out var group))
            {
                group = new TargetSlotGroup
                {
                    Assembly = ov.Assembly,
                    Namespace = ov.Namespace,
                    TypeName = ov.TypeName,
                    MethodName = ov.MethodName,
                    MethodToken = ov.MethodToken,
                    ParamCount = ov.ParamCount,
                    Parameters = ov.Parameters,
                    ReturnType = ov.ReturnType,
                    ReturnKind = ov.ReturnKind,
                    IsStatic = ov.IsStatic,
                    Rva = ov.MethodRva,
                    IsFolded = ov.IsFolded,
                };
                byKey[key] = group;
                result.Add(group);
            }
            group.SlotOverrides.Add(ov);
        }

        return result;
    }

    static bool InstallHookSlot(NativeBridge bridge, Il2CppApi il2cpp, TargetSlotGroup group)
    {
        IntPtr targetAddr = (IntPtr)((nint)bridge.LibIl2CppBase + (nint)group.Rva);
        IntPtr methodInfo = il2cpp.FindMethodInfo(group.Assembly, group.Namespace, group.TypeName, group.MethodName, group.ParamCount, group.MethodToken);
        IntPtr runtimePtr = Il2CppApi.ReadMethodPointer(methodInfo);

        PaeAndroidLog.Info(
            $"Target {group.TypeName}.{group.MethodName}: rva=0x{group.Rva:X} targetAddr=0x{targetAddr:X} " +
            $"methodInfo=0x{methodInfo:X} *(methodInfo)=0x{runtimePtr:X} match={runtimePtr == targetAddr}");

        if (runtimePtr != IntPtr.Zero && runtimePtr != targetAddr)
        {
            PaeAndroidLog.Warn($"MethodInfo pointer 0x{runtimePtr:X} differs from RVA address 0x{targetAddr:X}; using RVA.");
        }

        HookSlot slot = Il2CppHookEngine.CreateSlot(
            group.Assembly,
            group.Namespace,
            group.TypeName,
            group.MethodName,
            group.IsFolded,
            group.IsStatic,
            group.ReturnKind,
            group.ReturnType,
            group.Parameters,
            il2cpp,
            methodInfo,
            group.Hooks,
            entry => ResolveHookMethod(bridge.PaeDir, entry.HookAssembly, entry.HookType, entry.HookMethod, entry.HookMethodToken, entry.SingletonField, entry.ModDir),
            group.SlotOverrides,
            bridge.LibIl2CppBase);

        if (slot.BeforeHooks.Count == 0 && slot.AfterHooks.Count == 0 && slot.SlotGuards.Count == 0)
        {
            PaeAndroidLog.Warn($"Skipping native detour for {group.TypeName}.{group.MethodName}: no hooks bound cleanly.");
            return false;
        }

        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var gcHandle = GCHandle.Alloc(detour);
        PinnedObjects.Add(slot);
        PinnedObjects.Add(detour);
        PinnedObjects.Add(gcHandle);

        IntPtr detourPtr = Marshal.GetFunctionPointerForDelegate(detour);
        IntPtr stub = bridge.HookAddress(targetAddr, detourPtr, out IntPtr origPtr, out int errNo);
        if (stub == IntPtr.Zero)
        {
            PaeAndroidLog.Error($"Native hook failed for {group.TypeName}.{group.MethodName}: errno={errNo}");
            return false;
        }

        slot.OrigPtr = origPtr;
        PaeAndroidLog.Info($"Hooked {group.TypeName}.{group.MethodName} ({slot.BeforeHooks.Count + slot.AfterHooks.Count} hook(s), {slot.SlotGuards.Count} slot guard(s), stub=0x{stub:X}, orig=0x{origPtr:X})");
        return true;
    }

    static void RunStartupHooks(string paeDir, List<StartupHookEntry> startupHooks)
    {
        foreach (var entry in startupHooks)
        {
            string modTag = string.IsNullOrEmpty(entry.ModName) ? entry.HookAssembly : entry.ModName!;
            try
            {
                var (method, singleton) = ResolveHookMethod(
                    paeDir,
                    entry.HookAssembly,
                    entry.HookType,
                    entry.HookMethod,
                    entry.HookMethodToken,
                    entry.SingletonField,
                    entry.ModDir);
                method.Invoke(singleton, Array.Empty<object?>());
                PaeAndroidLog.Info($"RunAtGameStart [{modTag}] executed '{entry.Name}'.");
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Error($"Exception in RunAtGameStart [{modTag}] '{entry.Name}': {ex}");
            }
        }
    }

    static (MethodInfo Method, object? Singleton) ResolveHookMethod(
        string paeDir,
        string hookAssembly,
        string hookType,
        string hookMethod,
        uint hookMethodToken,
        string? singletonField,
        string? modDir = null)
    {
        Assembly asm = LoadModAssembly(paeDir, hookAssembly, modDir);
        Type type = asm.GetType(hookType, throwOnError: true)!;

        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        MethodInfo? method = null;
        if (hookMethodToken != 0)
        {
            foreach (var candidate in type.GetMethods(Flags))
            {
                if ((uint)candidate.MetadataToken == hookMethodToken && string.Equals(candidate.Name, hookMethod, StringComparison.Ordinal))
                {
                    method = candidate;
                    break;
                }
            }
        }
        method ??= type.GetMethod(hookMethod, Flags)
            ?? throw new MissingMethodException(hookType, hookMethod);

        object? singleton = null;
        if (!method.IsStatic)
        {
            string fieldName = string.IsNullOrEmpty(singletonField) ? "<>9" : singletonField;
            FieldInfo? fi = type.GetField(fieldName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            singleton = fi?.GetValue(null)
                ?? throw new InvalidOperationException($"Hook {hookType}.{hookMethod} is non-static and singleton field '{fieldName}' was not found.");
        }

        return (method, singleton);
    }

    static Assembly LoadModAssembly(string paeDir, string hookAssembly, string? modDir = null)
    {
        string modFile = hookAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? hookAssembly
            : hookAssembly + ".dll";

        string? modPath = null;
        if (!string.IsNullOrWhiteSpace(modDir))
        {
            string scopedPath = Path.Combine(modDir, modFile);
            if (File.Exists(scopedPath))
                modPath = scopedPath;
        }
        modPath ??= Path.Combine(paeDir, "mods", modFile);

        string normalized = Path.GetFullPath(modPath);
        if (LoadedModAssemblies.TryGetValue(normalized, out var cached))
            return cached;

        if (!File.Exists(normalized))
            throw new FileNotFoundException($"Mod assembly not found at '{normalized}'.", normalized);

        var loaded = HostAlc.LoadFromAssemblyPath(normalized);
        LoadedModAssemblies[normalized] = loaded;
        return loaded;
    }
}
