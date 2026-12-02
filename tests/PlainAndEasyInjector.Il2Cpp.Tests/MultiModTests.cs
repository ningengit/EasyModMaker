using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using PlainAndEasyInjector;
using PlainAndEasyInjector.Il2Cpp.Runtime;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public unsafe class MultiModTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int OrigComputeFn(int x, IntPtr methodInfo);

    static string MakeTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "pae-multimod-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    static HookEntry MakeIntEntry(string modName, string kind, string argMode, string hookMethod, bool returnsValue = false) =>
        new()
        {
            ModName = modName,
            Assembly = "GameAssembly.dll",
            TypeName = "SampleType",
            MethodName = "Compute",
            IsStatic = true,
            ReturnType = "System.Int32",
            ReturnKind = Il2CppAbiKind.I4,
            ParamCount = 1,
            Parameters =
            [
                new ParamSpec { Name = "x", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
            ],
            Kind = kind,
            ArgMode = argMode,
            HasSelf = true,
            ReturnsValue = returnsValue,
            HookAssembly = $"{modName}.dll",
            HookType = typeof(MultiModCallbacks).FullName!,
            HookMethod = hookMethod,
        };

    static void WriteManifest(string path, string? modName = null, params string[] startupNames)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var manifest = new HookManifest { ModName = modName };
        foreach (string s in startupNames)
        {
            manifest.StartupHooks.Add(new StartupHookEntry
            {
                Name = s,
                HookAssembly = $"{modName ?? "Mod"}.dll",
                HookType = "ModType",
                HookMethod = "Start",
            });
        }
        File.WriteAllText(path, JsonSerializer.Serialize(manifest));
    }

    [Fact]
    public void DiscoverManifests_MultipleMods_LoadsInDeterministicAlphabeticalOrder()
    {
        string paeDir = MakeTempDir();
        try
        {
            WriteManifest(Path.Combine(paeDir, "mods", "ZetaMod", "hooks.json"), "ZetaMod", "ZetaStart");
            WriteManifest(Path.Combine(paeDir, "mods", "alphaMod", "hooks.json"), "alphaMod", "AlphaStart");
            WriteManifest(Path.Combine(paeDir, "mods", "MiddleMod", "hooks.json"), "MiddleMod", "MidStart");

            var mods = PaeIl2CppBootstrap.DiscoverManifests(paeDir);
            Assert.Equal(3, mods.Count);
            Assert.Equal(["alphaMod", "MiddleMod", "ZetaMod"], mods.Select(m => m.ModName).ToArray());
            Assert.Equal("alphaMod", mods[0].Manifest.StartupHooks[0].ModName);
            Assert.Equal(Path.Combine(paeDir, "mods", "alphaMod"), mods[0].Manifest.StartupHooks[0].ModDir);
        }
        finally
        {
            Directory.Delete(paeDir, recursive: true);
        }
    }

    [Fact]
    public void DiscoverManifests_WithLoadOrderTxt_RespectsOrderIgnoresCommentsAndAppendsRemaining()
    {
        string paeDir = MakeTempDir();
        try
        {
            WriteManifest(Path.Combine(paeDir, "mods", "ModA", "hooks.json"), "ModA");
            WriteManifest(Path.Combine(paeDir, "mods", "ModB", "hooks.json"), "ModB");
            WriteManifest(Path.Combine(paeDir, "mods", "ModC", "hooks.json"), "ModC");
            WriteManifest(Path.Combine(paeDir, "mods", "ModD", "hooks.json"), "ModD");

            File.WriteAllText(
                Path.Combine(paeDir, "load_order.txt"),
                "# Primary mod load order\n\nModC\nNonExistentMod\n  ModA  \n# trailing comment\n");

            var mods = PaeIl2CppBootstrap.DiscoverManifests(paeDir);
            Assert.Equal(["ModC", "ModA", "ModB", "ModD"], mods.Select(m => m.ModName).ToArray());
        }
        finally
        {
            Directory.Delete(paeDir, recursive: true);
        }
    }

    [Fact]
    public void DiscoverManifests_LegacySingleHooksJson_UsedAsFallbackWhenNoModFoldersExist()
    {
        string paeDir = MakeTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(paeDir, "mods"));
            WriteManifest(Path.Combine(paeDir, "hooks.json"), null, "LegacyStart");

            var mods = PaeIl2CppBootstrap.DiscoverManifests(paeDir);
            Assert.Single(mods);
            Assert.Equal("Legacy", mods[0].ModName);
            Assert.Equal("LegacyStart", mods[0].Manifest.StartupHooks[0].Name);

            // Adding a per-mod folder supersedes the legacy single manifest.
            WriteManifest(Path.Combine(paeDir, "mods", "ModA", "hooks.json"), "ModA", "ModAStart");
            mods = PaeIl2CppBootstrap.DiscoverManifests(paeDir);
            Assert.Single(mods);
            Assert.Equal("ModA", mods[0].ModName);
        }
        finally
        {
            Directory.Delete(paeDir, recursive: true);
        }
    }

    [Fact]
    public void DiscoverManifests_MalformedModJson_IsolatedAndOtherModsStillLoad()
    {
        string paeDir = MakeTempDir();
        try
        {
            Directory.CreateDirectory(Path.Combine(paeDir, "mods", "BrokenMod"));
            File.WriteAllText(Path.Combine(paeDir, "mods", "BrokenMod", "hooks.json"), "{ invalid json");
            WriteManifest(Path.Combine(paeDir, "mods", "HealthyMod", "hooks.json"), "HealthyMod", "OkStart");

            var mods = PaeIl2CppBootstrap.DiscoverManifests(paeDir);
            Assert.Single(mods);
            Assert.Equal("HealthyMod", mods[0].ModName);
        }
        finally
        {
            Directory.Delete(paeDir, recursive: true);
        }
    }

    [Fact]
    public void HookSlot_TwoModsSameMethod_ChainsModifyArgsBeforeAndAfterInLoadOrder()
    {
        MultiModCallbacks.Events.Clear();
        int origReceived = 0;

        OrigComputeFn orig = (x, _) =>
        {
            origReceived = x;
            MultiModCallbacks.Events.Add($"Orig({x})");
            return x * 10;
        };

        var entries = new List<HookEntry>
        {
            MakeIntEntry("ModA", "Before", "ByRef", nameof(MultiModCallbacks.ModA_ModifyAddTwo)),
            MakeIntEntry("ModB", "Before", "ByRef", nameof(MultiModCallbacks.ModB_ModifyDouble)),
            MakeIntEntry("ModA", "After", "None", nameof(MultiModCallbacks.ModA_AfterAddOne), returnsValue: true),
            MakeIntEntry("ModB", "After", "None", nameof(MultiModCallbacks.ModB_AfterAddFive), returnsValue: true),
        };

        HookSlot slot = Il2CppHookEngine.CreateSlot(
            "GameAssembly.dll", "", "SampleType", "Compute",
            isFolded: false, isStatic: true, Il2CppAbiKind.I4, "System.Int32",
            entries[0].Parameters, api: null, IntPtr.Zero, entries,
            e => (typeof(MultiModCallbacks).GetMethod(e.HookMethod, BindingFlags.Public | BindingFlags.Static)!, null),
            slotOverrides: null, IntPtr.Zero);
        slot.OrigPtr = Marshal.GetFunctionPointerForDelegate(orig);

        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

        // Input x = 3:
        // ModA ModifyArgs: 3 -> 5
        // ModB ModifyArgs: 5 -> 10
        // Orig: 10 * 10 = 100
        // ModA After: 100 + 1 = 101
        // ModB After: 101 + 5 = 106
        int result = fn(3, (IntPtr)0x100);
        Assert.Equal(10, origReceived);
        Assert.Equal(106, result);
        Assert.Equal(
            ["ModA.Modify(3->5)", "ModB.Modify(5->10)", "Orig(10)", "ModA.After(100->101)", "ModB.After(101->106)"],
            MultiModCallbacks.Events);

        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void HookSlot_ErrorIsolation_ThrowingBeforeAfterAndBindFailure_DoNotBreakOtherMod()
    {
        MultiModCallbacks.Events.Clear();
        OrigComputeFn orig = (x, _) => x * 2;

        var entries = new List<HookEntry>
        {
            MakeIntEntry("BrokenBind", "Before", "ByValue", "DoesNotExistOnCallbacks"),
            MakeIntEntry("ThrowingMod", "Before", "ByValue", nameof(MultiModCallbacks.ThrowingBefore)),
            MakeIntEntry("HealthyMod", "Before", "ByRef", nameof(MultiModCallbacks.ModA_ModifyAddTwo)),
            MakeIntEntry("ThrowingMod", "After", "None", nameof(MultiModCallbacks.ThrowingAfter), returnsValue: true),
            MakeIntEntry("HealthyMod", "After", "None", nameof(MultiModCallbacks.ModB_AfterAddFive), returnsValue: true),
        };

        HookSlot slot = Il2CppHookEngine.CreateSlot(
            "GameAssembly.dll", "", "SampleType", "Compute",
            isFolded: false, isStatic: true, Il2CppAbiKind.I4, "System.Int32",
            entries[0].Parameters, api: null, IntPtr.Zero, entries,
            e => (typeof(MultiModCallbacks).GetMethod(e.HookMethod, BindingFlags.Public | BindingFlags.Static)
                ?? throw new MissingMethodException(e.HookType, e.HookMethod), null),
            slotOverrides: null, IntPtr.Zero);
        slot.OrigPtr = Marshal.GetFunctionPointerForDelegate(orig);

        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

        // BrokenBind fails at bind time; ThrowingMod throws in Before & After.
        // HealthyMod still adds 2 -> Orig computes (4 + 2) * 2 = 12 -> HealthyMod adds 5 -> 17.
        int result = fn(4, (IntPtr)0x100);
        Assert.Equal(17, result);
        Assert.Contains("ModA.Modify(4->6)", MultiModCallbacks.Events);
        Assert.Contains("ModB.After(12->17)", MultiModCallbacks.Events);

        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void AdditiveStaging_PreservesExistingModsReinstallsTargetPreservesBackupAndUninstallModRemovesSingleMod()
    {
        string tempRoot = MakeTempDir();
        try
        {
            string gameDir = Path.Combine(tempRoot, "game");
            string metaDir = Path.Combine(gameDir, "SampleGame_Data", "il2cpp_data", "Metadata");
            Directory.CreateDirectory(metaDir);
            string metaPath = Path.Combine(metaDir, "global-metadata.dat");
            byte[] originalMeta = [0xAF, 0x1B, 0xB1, 0xFA, 0x01, 0x02];
            File.WriteAllBytes(metaPath, originalMeta);

            string runtimeDll = Path.Combine(tempRoot, "PlainAndEasyInjector.Il2Cpp.Runtime.dll");
            string paeDll = Path.Combine(tempRoot, "PlainAndEasyInjector.dll");
            string stubDll = Path.Combine(tempRoot, "Assembly-CSharp.dll");
            string modADll = Path.Combine(tempRoot, "ModA.dll");
            string modADep = Path.Combine(tempRoot, "ModADep.dll");
            string modBDll = Path.Combine(tempRoot, "ModB.dll");
            File.WriteAllBytes(runtimeDll, [1]);
            File.WriteAllBytes(paeDll, [2]);
            File.WriteAllBytes(stubDll, [3]);
            File.WriteAllBytes(modADll, [10]);
            File.WriteAllBytes(modADep, [11]);
            File.WriteAllBytes(modBDll, [20]);

            // Install ModA with Tier-1 metadata patch v1
            byte[] patchedMeta1 = [0xAF, 0x1B, 0xB1, 0xFA, 0xAA];
            Il2CppBackendBase.StageDesktopPayload(
                gameDir, gameDir, metaPath, runtimeDll, paeDll, "11.0.0",
                "ModA", new HookManifest(), [modADll, modADep], [stubDll],
                patchedMeta1, backupMetadataInPlace: true);

            string backupMeta = Path.Combine(gameDir, "_PlainAndEasyInjector_backup", "global-metadata.dat");
            Assert.True(File.Exists(backupMeta));
            Assert.Equal(originalMeta, File.ReadAllBytes(backupMeta));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModA", "hooks.json")));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModA", "ModADep.dll")));

            // Install ModB with Tier-1 metadata patch v2 -> backup MUST still contain originalMeta, ModA preserved!
            byte[] patchedMeta2 = [0xAF, 0x1B, 0xB1, 0xFA, 0xBB];
            Il2CppBackendBase.StageDesktopPayload(
                gameDir, gameDir, metaPath, runtimeDll, paeDll, "11.0.0",
                "ModB", new HookManifest(), [modBDll], [stubDll],
                patchedMeta2, backupMetadataInPlace: true);

            Assert.Equal(originalMeta, File.ReadAllBytes(backupMeta));
            Assert.Equal(patchedMeta2, File.ReadAllBytes(metaPath));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModA", "hooks.json")));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModB", "hooks.json")));

            // Reinstall ModA without ModADep.dll -> old ModADep cleaned inside ModA, ModB still preserved!
            Il2CppBackendBase.StageDesktopPayload(
                gameDir, gameDir, metaPath, runtimeDll, paeDll, "11.0.0",
                "ModA", new HookManifest(), [modADll], [stubDll],
                patchedMetadataBytes: null, backupMetadataInPlace: true);

            Assert.False(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModA", "ModADep.dll")));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModA", "ModA.dll")));
            Assert.True(File.Exists(Path.Combine(gameDir, "pae", "mods", "ModB", "hooks.json")));

            // UninstallMod removes ModA cleanly while preserving ModB and rejecting traversal paths.
            Assert.False(Patcher.UninstallMod(gameDir, "../ModB"));
            Assert.True(Patcher.UninstallMod(gameDir, "ModA"));
            Assert.False(Patcher.UninstallMod(gameDir, "ModA"));
            Assert.False(Directory.Exists(Path.Combine(gameDir, "pae", "mods", "ModA")));
            Assert.True(Directory.Exists(Path.Combine(gameDir, "pae", "mods", "ModB")));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    public static class MultiModCallbacks
    {
        public static readonly List<string> Events = new();

        public static void ModA_ModifyAddTwo(object? _, ref int x)
        {
            Events.Add($"ModA.Modify({x}->{x + 2})");
            x += 2;
        }

        public static void ModB_ModifyDouble(object? _, ref int x)
        {
            Events.Add($"ModB.Modify({x}->{x * 2})");
            x *= 2;
        }

        public static int ModA_AfterAddOne(object? _, int ret)
        {
            Events.Add($"ModA.After({ret}->{ret + 1})");
            return ret + 1;
        }

        public static int ModB_AfterAddFive(object? _, int ret)
        {
            Events.Add($"ModB.After({ret}->{ret + 5})");
            return ret + 5;
        }

        public static void ThrowingBefore(object? _, int x)
            => throw new InvalidOperationException("Boom in Before");

        public static int ThrowingAfter(object? _, int ret)
            => throw new InvalidOperationException("Boom in After");
    }
}
