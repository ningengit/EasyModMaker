using AssetBundleModifier;
using AssetsTools.NET;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class ModPlanTests
{
    private sealed class FakeKvp { public string defaultEn = ""; }
    private sealed class FakeItem { public string label = ""; }
    private sealed class FakeScript
    {
        public string m_text = "";
        public float m_speed = 0f;
        public List<FakeKvp> kvps = new();
        public FakeItem[] items = [];
        public string[] tags = [];
        public FakeTarget targetRef = new();
    }

    private sealed class FakeTarget { }

    private sealed class InMemoryHost : IPatchHost
    {
        private readonly Dictionary<(string File, string? Inner, long PathId), AssetTypeValueField> assets = new();
        public HashSet<AssetAddress> Dirty { get; } = new();

        public string DataDirectory => ".";
        public PatchOptions Options { get; } = new();

        public void Add(AssetAddress addr, AssetTypeValueField root)
            => assets[(addr.File, addr.Inner, addr.PathId)] = root;

        public AssetTypeValueField GetRootField(AssetAddress address)
            => assets[(address.File, address.Inner, address.PathId)];

        public bool AssetExists(AssetAddress address)
            => assets.ContainsKey((address.File, address.Inner, address.PathId));

        public int? TryGetAssetClassId(AssetAddress address) => null;
        public string? TryGetAssetTypeName(AssetAddress address) => null;

        public int ResolveFileId(AssetContainer from, AssetContainer to)
            => from.Equals(to) ? 0 : throw new ModPatchException($"Cross-container ref {from} -> {to} not configured.");

        public void MarkDirty(AssetAddress address) => Dirty.Add(address);
        public MemoryStream GetResourceStream(string resourceName, bool allowCreate) => throw new NotSupportedException();
        public long AppendOrReplaceResourceSlice(string resourceName, long oldOffset, long oldSize, byte[] newData) => throw new NotSupportedException();
        public long AppendResourceBytes(string resourceName, byte[] data, bool allowCreate) => throw new NotSupportedException();
        public void FindOrCreateAudioResourceTarget(AssetContainer container, out string mSource, out string resName) => throw new NotSupportedException();
        public long AllocateNextPathId(AssetContainer container) => throw new NotSupportedException();
        public (long PathId, AssetTypeValueField Field) CreateOrGetNamedAsset(AssetContainer container, int classId, string assetName) => throw new NotSupportedException();
        public long AddAsset(AssetContainer container, int classId, AssetTypeValueField baseField, long? requestedPathId = null) => throw new NotSupportedException();
        public void RegisterAssetForLoad(AssetContainer container, long pathId, string containerKey) => throw new NotSupportedException();
        public string? CacheAddedSource(string subfolder, string fileName, string sourcePath) => null;
        public AssetTypeValueField CreateArrayElementTemplate(AssetTypeValueField arrayField) => throw new NotSupportedException();
        public void RecordAddedAsset(AddedAssetRecord record) => throw new NotSupportedException();
        public string ResolveLocalFile(string relativeOrAbsolutePath) => relativeOrAbsolutePath;
        public void Log(string message) { }
    }

    private static AssetTypeValueField MakeScalar(string name, AssetValueType vt, string typeName, object? val)
    {
        var tf = new AssetTypeTemplateField { Name = name, Type = typeName, ValueType = vt, HasValue = true };
        var f = new AssetTypeValueField { TemplateField = tf, Value = new AssetTypeValue(vt, val), Children = new List<AssetTypeValueField>() };
        return f;
    }

    private static AssetTypeValueField MakeObj(string name, string typeName, params AssetTypeValueField[] children)
    {
        var tf = new AssetTypeTemplateField { Name = name, Type = typeName, ValueType = AssetValueType.None };
        return new AssetTypeValueField { TemplateField = tf, Children = new List<AssetTypeValueField>(children) };
    }

    private static AssetTypeValueField MakeArrayWrapper(string name, params AssetTypeValueField[] elements)
    {
        var arrTf = new AssetTypeTemplateField { Name = "Array", Type = "Array", IsArray = true, ValueType = AssetValueType.Array };
        var arrField = new AssetTypeValueField
        {
            TemplateField = arrTf,
            Value = new AssetTypeValue(AssetValueType.Array, new AssetTypeArrayInfo { size = elements.Length }),
            Children = new List<AssetTypeValueField>(elements)
        };
        return MakeObj(name, "vector", arrField);
    }

    private static (InMemoryHost Host, Handle<FakeScript> MainHandle, Handle<FakeTarget> RefHandle) CreateFixture()
    {
        var host = new InMemoryHost();
        var mainAddr = new AssetAddress("sharedassets1.assets", 10);
        var refAddr = new AssetAddress("sharedassets1.assets", 99);

        var root = MakeObj("Base", "MonoBehaviour",
            MakeScalar("m_text", AssetValueType.String, "string", "Original"),
            MakeScalar("m_speed", AssetValueType.Float, "float", 1.5f),
            MakeArrayWrapper("kvps",
                MakeObj("data", "TypedKvp", MakeScalar("defaultEn", AssetValueType.String, "string", "Hello")),
                MakeObj("data", "TypedKvp", MakeScalar("defaultEn", AssetValueType.String, "string", "World"))),
            MakeArrayWrapper("items",
                MakeObj("data", "Item", MakeScalar("label", AssetValueType.String, "string", "First")),
                MakeObj("data", "Item", MakeScalar("label", AssetValueType.String, "string", "Second"))),
            MakeArrayWrapper("tags",
                MakeScalar("data", AssetValueType.String, "string", "one"),
                MakeScalar("data", AssetValueType.String, "string", "two")),
            MakeObj("targetRef", "PPtr<MonoBehaviour>",
                MakeScalar("m_FileID", AssetValueType.Int32, "int", 12),
                MakeScalar("m_PathID", AssetValueType.Int64, "SInt64", 1234L)));

        host.Add(mainAddr, root);
        host.Add(refAddr, MakeObj("Base", "MonoBehaviour"));
        return (host, new Handle<FakeScript>(mainAddr), new Handle<FakeTarget>(refAddr));
    }

    [Fact]
    public void UpdateVerifyIsSideEffectFreeAndApplyTransformsAndMarksDirty()
    {
        var (host, main, target) = CreateFixture();
        int transformCalls = 0;

        var plan = new ModPlan();
        plan.Edit(main, e =>
        {
            e.Set(x => x.m_text, "Servus", expected: "Original");
            e.Update(x => x.m_speed, s => { transformCalls++; return s * 2f; });
            e.ForEach(x => x.kvps, k => k.Update(el => el.defaultEn, s => { transformCalls++; return s + "!"; }));
            e.ForEach(x => x.items, (item, i) => item.Set(el => el.label, $"Idx-{i}"));
            e.ForEach(x => x.tags, t => t.UpdateSelf(s => s.ToUpperInvariant()));
            e.SetRef(x => x.targetRef, target);
        });

        foreach (IPatchOp op in plan.Operations)
            op.Verify(new PatchVerifyContext(op.Target, host));

        Assert.Equal(0, transformCalls);
        Assert.Empty(host.Dirty);

        foreach (IPatchOp op in plan.Operations)
            op.Apply(new PatchApplyContext(op.Target, host));

        Assert.Equal(3, transformCalls); // 1 m_speed + 2 kvps
        Assert.Contains(main.Address, host.Dirty);

        AssetTypeValueField root = host.GetRootField(main.Address);
        Assert.Equal("Servus", root["m_text"].AsString);
        Assert.Equal(3.0f, root["m_speed"].AsFloat);
        Assert.Equal("Hello!", root["kvps"]["Array"].Children[0]["defaultEn"].AsString);
        Assert.Equal("World!", root["kvps"]["Array"].Children[1]["defaultEn"].AsString);
        Assert.Equal("Idx-0", root["items"]["Array"].Children[0]["label"].AsString);
        Assert.Equal("Idx-1", root["items"]["Array"].Children[1]["label"].AsString);
        Assert.Equal("ONE", root["tags"]["Array"].Children[0].AsString);
        Assert.Equal("TWO", root["tags"]["Array"].Children[1].AsString);
        Assert.Equal(0, root["targetRef"]["m_FileID"].AsInt);
        Assert.Equal(99L, root["targetRef"]["m_PathID"].AsLong);
    }

    [Fact]
    public void ExpectedMismatchThrowsDuringVerifyWithoutMutating()
    {
        var (host, main, _) = CreateFixture();
        var plan = new ModPlan();
        plan.Edit(main).Set(x => x.m_text, "Changed", expected: "WrongExpected");

        IPatchOp op = Assert.Single(plan.Operations);
        Assert.Throws<ModPatchException>(() => op.Verify(new PatchVerifyContext(op.Target, host)));
        Assert.Equal("Original", host.GetRootField(main.Address)["m_text"].AsString);
    }

    [Fact]
    public void AddedAssetsManifestSupportsSchemaV1AndLegacyBareArray()
    {
        var v1 = new AddedAssetsManifest
        {
            Assets =
            [
                new AddedAssetRecord
                {
                    Name = "TestClip",
                    AssetName = "TestClip",
                    Kind = "Audio",
                    File = "StreamingAssets/kh_scenes",
                    Inner = "BuildPlayer-HOS_Hall_02.sharedAssets",
                    PathId = 42,
                    CacheFile = "AddedAssets/TestClip.wav"
                }
            ]
        };

        string json = AddedAssetsManifest.Serialize(v1);
        Assert.Contains("\"schemaVersion\": 1", json);
        AddedAssetsManifest parsedV1 = AddedAssetsManifest.Deserialize(json);
        Assert.Equal(1, parsedV1.SchemaVersion);
        AddedAssetRecord rec = Assert.Single(parsedV1.Assets);
        Assert.Equal("TestClip", rec.Name);
        Assert.Equal(42L, rec.PathId);

        const string legacyJson = """
        [
          {
            "Name": "OldTex",
            "AssetName": "OldTex",
            "Kind": "Texture",
            "File": "sharedassets1.assets",
            "PathId": 77,
            "CacheFile": "AddedAssets/OldTex.png"
          }
        ]
        """;
        AddedAssetsManifest parsedLegacy = AddedAssetsManifest.Deserialize(legacyJson);
        Assert.Equal(1, parsedLegacy.SchemaVersion);
        AddedAssetRecord legacyRec = Assert.Single(parsedLegacy.Assets);
        Assert.Equal("OldTex", legacyRec.Name);
        Assert.Equal(77L, legacyRec.PathId);
    }
}
