#if NET
using AssetBundleModifier.Generator;
using Mono.Cecil;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class GeneratorTests
{
    [Fact]
    public void ManagedTypeIndex_ResolvesPublicNestedAndPublicized_RejectsUnpublicizedInternalAndGeneric()
    {
        string dir = Path.Combine(Path.GetTempPath(), "abm-gen-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            BuildSyntheticAssembly(Path.Combine(dir, "SampleGame.dll"), asmName: "SampleGame");
            BuildSyntheticAssembly(Path.Combine(dir, "InternalPlugin.dll"), asmName: "InternalPlugin");

            using ManagedTypeIndex index = ManagedTypeIndex.Load(dir, new[] { "SampleGame" });

            ResolvedManagedType pub = index.ResolveMonoScript("SampleGame.dll", "Demo", "PublicScript");
            Assert.True(pub.Resolved);
            Assert.Equal("global::Demo.PublicScript", pub.CSharpType);
            Assert.Equal("PublicScript", pub.ShortTypeName);

            ResolvedManagedType nested = index.ResolveMonoScript("SampleGame", "Demo", "PublicScript/NestedState");
            Assert.True(nested.Resolved);
            Assert.Equal("global::Demo.PublicScript.NestedState", nested.CSharpType);
            Assert.Equal("NestedState", nested.ShortTypeName);

            ResolvedManagedType publicizedInternal = index.ResolveMonoScript("SampleGame", "Demo", "InternalScript");
            Assert.True(publicizedInternal.Resolved);
            Assert.Equal("global::Demo.InternalScript", publicizedInternal.CSharpType);

            ResolvedManagedType hiddenInternal = index.ResolveMonoScript("InternalPlugin", "Demo", "InternalScript");
            Assert.False(hiddenInternal.Resolved);
            Assert.Equal(ManagedTypeIndex.RawAssetCSharpType, hiddenInternal.CSharpType);

            ResolvedManagedType openGeneric = index.ResolveMonoScript("SampleGame", "Demo", "GenericScript`1");
            Assert.False(openGeneric.Resolved);
            Assert.Equal(ManagedTypeIndex.RawAssetCSharpType, openGeneric.CSharpType);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IdentifierNaming_AssignsDeterministicCollisionFreeNames()
    {
        Assert.Equal("Level0", IdentifierNaming.FileToClassName("level0"));
        Assert.Equal("SharedAssets1", IdentifierNaming.FileToClassName("sharedassets1.assets"));
        Assert.Equal("DollData", IdentifierNaming.FileToClassName("StreamingAssets/doll_data"));
        Assert.Equal("DOLL_LAB_SharedAssets", IdentifierNaming.InnerToClassName("BuildPlayer-DOLL_LAB.sharedAssets"));

        var t1 = new ResolvedManagedType("global::Demo.TypeA", "TypeA", "Demo.TypeA", true);
        var t2 = new ResolvedManagedType("global::Demo.TypeB", "TypeB", "Demo.TypeB", true);
        var t3 = new ResolvedManagedType("global::UnityEngine.RectTransform", "RectTransform", "RectTransform", true);

        var assets = new List<ScannedAssetInfo>
        {
            new(-50L, "MonoBehaviour", "", "Credits", t1),           // collides with enclosing class name!
            new(10L, "MonoBehaviour", "Banner", "", t1),             // same name, different type
            new(20L, "MonoBehaviour", "Banner", "", t2),             // same name, different type
            new(30L, "MonoBehaviour", "Banner", "", t1),             // duplicate type + name
            new(40L, "MonoBehaviour", "class", "", t1),              // C# keyword
            new(50L, "RectTransform", "", "Container", t3),          // reserved "Container"
        };

        List<(ScannedAssetInfo Asset, string Symbol, string DisplayName)> assigned =
            IdentifierNaming.AssignHandleNames(assets, enclosingClassName: "Credits");

        Assert.Equal(6, assigned.Count);
        Assert.Equal(6, assigned.Select(a => a.Symbol).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(assigned, a => a.Symbol == "Credits");
        Assert.DoesNotContain(assigned, a => a.Symbol == "Container");
        Assert.DoesNotContain(assigned, a => a.Symbol == "class");
        Assert.Contains(assigned, a => a.Asset.PathId == -50L && a.Symbol == "Credits_Asset");
        Assert.Contains(assigned, a => a.Asset.PathId == 10L && a.Symbol == "Banner_TypeA_10");
        Assert.Contains(assigned, a => a.Asset.PathId == 20L && a.Symbol == "Banner_TypeB");
        Assert.Contains(assigned, a => a.Asset.PathId == 30L && a.Symbol == "Banner_TypeA_30");
    }

    [Fact]
    public void SyncManifestDiff_DetectsAddedRemovedMovedAndTypeChanged()
    {
        var oldM = new SyncManifest
        {
            Handles =
            {
                new SyncManifestHandle { Symbol = "Level0.Title", File = "level0", PathId = 10, CSharpType = "global::Demo.TitleA" },
                new SyncManifestHandle { Symbol = "Level0.Prompt", File = "level0", PathId = 11, CSharpType = "global::Demo.Prompt" },
                new SyncManifestHandle { Symbol = "Level0.Removed", File = "level0", PathId = 12, CSharpType = "global::Demo.Old" }
            }
        };

        var newM = new SyncManifest
        {
            Handles =
            {
                new SyncManifestHandle { Symbol = "Level0.Title", File = "level0", PathId = 10, CSharpType = "global::Demo.TitleB" },
                new SyncManifestHandle { Symbol = "Level0.Prompt", File = "level0", PathId = 99, CSharpType = "global::Demo.Prompt" },
                new SyncManifestHandle { Symbol = "Level0.Added", File = "level0", PathId = 100, CSharpType = "global::Demo.New" }
            }
        };

        SyncManifestDiffResult diff = SyncManifestDiffResult.Compute(oldM, newM);

        Assert.Single(diff.Added);
        Assert.Equal("Level0.Added", diff.Added[0].Symbol);
        Assert.Single(diff.Removed);
        Assert.Equal("Level0.Removed", diff.Removed[0].Symbol);
        Assert.Single(diff.MovedPathId);
        Assert.Equal(11, diff.MovedPathId[0].Old.PathId);
        Assert.Equal(99, diff.MovedPathId[0].New.PathId);
        Assert.Single(diff.TypeChanged);
        Assert.Equal("global::Demo.TitleB", diff.TypeChanged[0].New.CSharpType);
    }

    [Fact]
    public void BuildGameApiPropsAndCsproj_ContainsGuardsAndOnlyConfiguredPublicize()
    {
        var cfg = new SyncConfig
        {
            GameName = "TestGame",
            Namespace = "TestMod.GameAssets",
            FrameworkVersion = "0.1.0-dev",
            PublicizeAssemblies = { "Assembly-CSharp", "UnityEngine.CoreModule", "PluginA" }
        };

        string props = GameApiGenerator.BuildGameApiPropsText(@"C:\Games\Test_Data\Managed", cfg);
        string csproj = GameApiGenerator.BuildGameApiCsprojText(cfg);

        Assert.Contains("_AbmValidateGameApiTfm", props);
        Assert.Contains("_AbmValidateGameManaged", props);
        Assert.Contains("Private=\"false\"", props);
        Assert.Contains("ManagePackageVersionsCentrally", props);
        Assert.Contains("<Publicize Include=\"Assembly-CSharp\"", props);
        Assert.Contains("<Publicize Include=\"PluginA\"", props);
        Assert.DoesNotContain("<Publicize Include=\"UnityEngine.CoreModule\"", props);

        Assert.Contains("<TargetFramework>netstandard2.1</TargetFramework>", csproj);
        Assert.Contains("UseLocalFramework", csproj);
        Assert.Contains("ManagePackageVersionsCentrally", csproj);
    }

    private static void BuildSyntheticAssembly(string path, string asmName)
    {
        using var asm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(asmName, new Version(1, 0, 0, 0)),
            asmName,
            ModuleKind.Dll);

        ModuleDefinition mod = asm.MainModule;
        TypeReference objRef = mod.TypeSystem.Object;

        var pub = new TypeDefinition("Demo", "PublicScript", TypeAttributes.Public | TypeAttributes.Class, objRef);
        mod.Types.Add(pub);

        var nested = new TypeDefinition("", "NestedState", TypeAttributes.NestedPublic | TypeAttributes.Class, objRef);
        pub.NestedTypes.Add(nested);

        var intl = new TypeDefinition("Demo", "InternalScript", TypeAttributes.NotPublic | TypeAttributes.Class, objRef);
        mod.Types.Add(intl);

        var gen = new TypeDefinition("Demo", "GenericScript`1", TypeAttributes.Public | TypeAttributes.Class, objRef);
        gen.GenericParameters.Add(new GenericParameter("T", gen));
        mod.Types.Add(gen);

        asm.Write(path);
    }
}
#endif
