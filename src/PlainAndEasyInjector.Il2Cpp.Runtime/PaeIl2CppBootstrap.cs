using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using PlainAndEasyInjector.Logging;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

public static class PaeIl2CppBootstrap
{
    // Pin delegates and GCHandles forever so native trampolines never jump to collected stubs.
    static readonly List<object> PinnedObjects = new();
    static readonly Dictionary<string, Assembly> LoadedModAssemblies = new(StringComparer.OrdinalIgnoreCase);

    public static unsafe int Initialize(IntPtr ctxPtr)
    {
        try
        {
            var bridge = new NativeBridge((PaeNativeBridgeContext*)ctxPtr);
            ConfigureLogging(bridge.PaeDir);
            PaeAndroidLog.Info($"Managed CoreCLR booted: {RuntimeInformation.FrameworkDescription}, base=0x{bridge.LibIl2CppBase:X}");

            var manifestPath = Path.Combine(bridge.PaeDir, "hooks.json");
            if (!File.Exists(manifestPath))
            {
                PaeAndroidLog.Warn($"No hooks.json found at '{manifestPath}'.");
                return 0;
            }

            var manifest = JsonSerializer.Deserialize<HookManifest>(File.ReadAllText(manifestPath))
                ?? throw new InvalidDataException("hooks.json deserialized to null.");

            if (bridge.LibIl2CppHandle == IntPtr.Zero || bridge.LibIl2CppBase == IntPtr.Zero)
            {
                PaeAndroidLog.Error("Native bridge did not provide libil2cpp.so handle/base.");
                return -2;
            }

            PreloadStubAssemblies(bridge.PaeDir);
            InstallAssemblyResolver(bridge.PaeDir);

            var il2cpp = new Il2CppApi(bridge.LibIl2CppHandle);
            il2cpp.EnsureThreadAttached();
            MemberAccess.Backend = new Il2CppMemberAccessBackend(il2cpp);

            var groups = GroupHooksByTarget(manifest.Hooks);
            int installedSlots = 0;

            foreach (var group in groups)
            {
                if (InstallHookSlot(bridge, il2cpp, group))
                    installedSlots++;
            }

            PaeAndroidLog.Info($"Installed {manifest.Hooks.Count} IL2CPP hook(s) across {installedSlots}/{groups.Count} target(s).");

            RunStartupHooks(bridge.PaeDir, manifest.StartupHooks);
            return 0;
        }
        catch (Exception ex)
        {
            PaeAndroidLog.Error($"Bootstrap exception: {ex}");
            return -1;
        }
    }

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

    static void InstallAssemblyResolver(string paeDir)
    {
        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            string fileName = name.Name + ".dll";
            foreach (string dir in new[] { Path.Combine(paeDir, "mods"), Path.Combine(paeDir, "stubs"), paeDir, Path.Combine(paeDir, "bcl") })
            {
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                    return ctx.LoadFromAssemblyPath(candidate);
            }
            return null;
        };
    }

    static void PreloadStubAssemblies(string paeDir)
    {
        string stubsDir = Path.Combine(paeDir, "stubs");
        if (!Directory.Exists(stubsDir)) return;

        foreach (string dll in Directory.EnumerateFiles(stubsDir, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                AssemblyLoadContext.Default.LoadFromAssemblyPath(dll);
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Warn($"Could not preload stub '{Path.GetFileName(dll)}': {ex.Message}");
            }
        }
    }

    static List<List<HookEntry>> GroupHooksByTarget(List<HookEntry> hooks)
    {
        var result = new List<List<HookEntry>>();
        var byKey = new Dictionary<(ulong Rva, uint Token, string Assembly, string Namespace, string TypeName, string MethodName, int ParamCount), List<HookEntry>>();

        foreach (var h in hooks)
        {
            var key = (h.Rva, h.MethodToken, h.Assembly, h.Namespace, h.TypeName, h.MethodName, h.ParamCount);
            if (!byKey.TryGetValue(key, out var list))
            {
                list = new List<HookEntry>();
                byKey[key] = list;
                result.Add(list);
            }
            list.Add(h);
        }
        return result;
    }

    static bool InstallHookSlot(NativeBridge bridge, Il2CppApi il2cpp, List<HookEntry> entries)
    {
        HookEntry first = entries[0];
        IntPtr targetAddr = (IntPtr)((nint)bridge.LibIl2CppBase + (nint)first.Rva);
        IntPtr methodInfo = il2cpp.FindMethodInfo(first.Assembly, first.Namespace, first.TypeName, first.MethodName, first.ParamCount, first.MethodToken);
        IntPtr runtimePtr = Il2CppApi.ReadMethodPointer(methodInfo);

        PaeAndroidLog.Info(
            $"Target {first.TypeName}.{first.MethodName}: rva=0x{first.Rva:X} targetAddr=0x{targetAddr:X} " +
            $"methodInfo=0x{methodInfo:X} *(methodInfo)=0x{runtimePtr:X} match={runtimePtr == targetAddr}");

        if (runtimePtr != IntPtr.Zero && runtimePtr != targetAddr)
        {
            PaeAndroidLog.Warn($"MethodInfo pointer 0x{runtimePtr:X} differs from RVA address 0x{targetAddr:X}; using RVA.");
        }

        HookSlot slot = Il2CppHookEngine.CreateSlot(
            first,
            il2cpp,
            methodInfo,
            entries,
            entry => ResolveHookMethod(bridge.PaeDir, entry.HookAssembly, entry.HookType, entry.HookMethod, entry.HookMethodToken, entry.SingletonField));

        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var gcHandle = GCHandle.Alloc(detour);
        PinnedObjects.Add(slot);
        PinnedObjects.Add(detour);
        PinnedObjects.Add(gcHandle);

        IntPtr detourPtr = Marshal.GetFunctionPointerForDelegate(detour);
        IntPtr stub = bridge.HookAddress(targetAddr, detourPtr, out IntPtr origPtr, out int errNo);
        if (stub == IntPtr.Zero)
        {
            PaeAndroidLog.Error($"ShadowHook failed for {first.TypeName}.{first.MethodName}: errno={errNo}");
            return false;
        }

        slot.OrigPtr = origPtr;
        PaeAndroidLog.Info($"Hooked {first.TypeName}.{first.MethodName} ({entries.Count} hook(s), stub=0x{stub:X}, orig=0x{origPtr:X})");
        return true;
    }

    static void RunStartupHooks(string paeDir, List<StartupHookEntry> startupHooks)
    {
        foreach (var entry in startupHooks)
        {
            try
            {
                var (method, singleton) = ResolveHookMethod(
                    paeDir,
                    entry.HookAssembly,
                    entry.HookType,
                    entry.HookMethod,
                    entry.HookMethodToken,
                    entry.SingletonField);
                method.Invoke(singleton, Array.Empty<object?>());
                PaeAndroidLog.Info($"RunAtGameStart executed '{entry.Name}'.");
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Error($"Exception in RunAtGameStart '{entry.Name}': {ex}");
            }
        }
    }

    static (MethodInfo Method, object? Singleton) ResolveHookMethod(
        string paeDir,
        string hookAssembly,
        string hookType,
        string hookMethod,
        uint hookMethodToken,
        string? singletonField)
    {
        Assembly asm = LoadModAssembly(paeDir, hookAssembly);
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

    static Assembly LoadModAssembly(string paeDir, string hookAssembly)
    {
        string modFile = hookAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? hookAssembly
            : hookAssembly + ".dll";
        if (LoadedModAssemblies.TryGetValue(modFile, out var cached))
            return cached;

        string modPath = Path.Combine(paeDir, "mods", modFile);
        if (!File.Exists(modPath))
            throw new FileNotFoundException($"Mod assembly not found at '{modPath}'.", modPath);

        var loaded = AssemblyLoadContext.Default.LoadFromAssemblyPath(modPath);
        LoadedModAssemblies[modFile] = loaded;
        return loaded;
    }
}
