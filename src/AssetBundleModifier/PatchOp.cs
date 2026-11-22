using AssetsTools.NET;

namespace AssetBundleModifier;

public interface IPatchHost
{
    string DataDirectory { get; }
    PatchOptions Options { get; }
    AssetTypeValueField GetRootField(AssetAddress address);
    bool AssetExists(AssetAddress address);
    int? TryGetAssetClassId(AssetAddress address);
    string? TryGetAssetTypeName(AssetAddress address);
    int ResolveFileId(AssetContainer from, AssetContainer to);
    void MarkDirty(AssetAddress address);
    MemoryStream GetResourceStream(string resourceName, bool allowCreate);
    long AppendOrReplaceResourceSlice(string resourceName, long oldOffset, long oldSize, byte[] newData);
    long AppendResourceBytes(string resourceName, byte[] data, bool allowCreate);
    void FindOrCreateAudioResourceTarget(AssetContainer container, out string mSource, out string resName);
    long AllocateNextPathId(AssetContainer container);
    (long PathId, AssetTypeValueField Field) CreateOrGetNamedAsset(AssetContainer container, int classId, string assetName);
    long AddAsset(AssetContainer container, int classId, AssetTypeValueField baseField, long? requestedPathId = null);
    void RegisterAssetForLoad(AssetContainer container, long pathId, string containerKey);
    string? CacheAddedSource(string subfolder, string fileName, string sourcePath);
    AssetTypeValueField CreateArrayElementTemplate(AssetTypeValueField arrayField);
    void RecordAddedAsset(AddedAssetRecord record);
    string ResolveLocalFile(string relativeOrAbsolutePath);
    void Log(string message);
}

public sealed class PatchVerifyContext
{
    private readonly IPatchHost host;

    public PatchVerifyContext(AssetAddress target, IPatchHost host)
    {
        Target = target;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public AssetAddress Target { get; }
    public string DataDirectory => host.DataDirectory;
    public PatchOptions Options => host.Options;

    public AssetTypeValueField GetRootField() => host.GetRootField(Target);
    public AssetTypeValueField GetRootField(AssetAddress address) => host.GetRootField(address);
    public bool AssetExists(AssetAddress address) => host.AssetExists(address);
    public int? TryGetAssetClassId(AssetAddress address) => host.TryGetAssetClassId(address);
    public string? TryGetAssetTypeName(AssetAddress address) => host.TryGetAssetTypeName(address);
    public int ResolveFileId(AssetContainer from, AssetContainer to) => host.ResolveFileId(from, to);
    public string ResolveLocalFile(string relativeOrAbsolutePath) => host.ResolveLocalFile(relativeOrAbsolutePath);

    public void EnsureTargetAssetExists()
    {
        if (!host.AssetExists(Target))
            throw new ModPatchException($"Asset not found: {Target}.");

        if (Target.ExpectedTypeName != null)
        {
            string? actual = host.TryGetAssetTypeName(Target);
            if (!string.IsNullOrEmpty(actual) && !MatchesExpectedTypeName(Target.ExpectedTypeName, actual!))
            {
                throw new ModPatchException(
                    $"Asset {Target} has runtime type '{actual}', expected '{Target.ExpectedTypeName}'.");
            }
        }
    }

    private static bool MatchesExpectedTypeName(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal))
            return true;

        int dot = expected.LastIndexOf('.');
        if (dot >= 0)
        {
            string shortExpected = expected.Substring(dot + 1);
            if (string.Equals(shortExpected, actual, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

public sealed class PatchApplyContext
{
    private readonly IPatchHost host;

    public PatchApplyContext(AssetAddress target, IPatchHost host)
    {
        Target = target;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public AssetAddress Target { get; }
    public string DataDirectory => host.DataDirectory;
    public PatchOptions Options => host.Options;

    public AssetTypeValueField GetRootField() => host.GetRootField(Target);
    public AssetTypeValueField GetRootField(AssetAddress address) => host.GetRootField(address);
    public bool AssetExists(AssetAddress address) => host.AssetExists(address);
    public int? TryGetAssetClassId(AssetAddress address) => host.TryGetAssetClassId(address);
    public string? TryGetAssetTypeName(AssetAddress address) => host.TryGetAssetTypeName(address);
    public int ResolveFileId(AssetContainer from, AssetContainer to) => host.ResolveFileId(from, to);
    public string ResolveLocalFile(string relativeOrAbsolutePath) => host.ResolveLocalFile(relativeOrAbsolutePath);

    public void MarkDirty() => host.MarkDirty(Target);
    public void MarkDirty(AssetAddress address) => host.MarkDirty(address);

    public MemoryStream GetResourceStream(string resourceName, bool allowCreate)
        => host.GetResourceStream(resourceName, allowCreate);

    public long AppendOrReplaceResourceSlice(string resourceName, long oldOffset, long oldSize, byte[] newData)
        => host.AppendOrReplaceResourceSlice(resourceName, oldOffset, oldSize, newData);

    public long AppendResourceBytes(string resourceName, byte[] data, bool allowCreate)
        => host.AppendResourceBytes(resourceName, data, allowCreate);

    public void FindOrCreateAudioResourceTarget(AssetContainer container, out string mSource, out string resName)
        => host.FindOrCreateAudioResourceTarget(container, out mSource, out resName);

    public long AllocateNextPathId(AssetContainer container)
        => host.AllocateNextPathId(container);

    public (long PathId, AssetTypeValueField Field) CreateOrGetNamedAsset(AssetContainer container, int classId, string assetName)
        => host.CreateOrGetNamedAsset(container, classId, assetName);

    public long AddAsset(AssetContainer container, int classId, AssetTypeValueField baseField, long? requestedPathId = null)
        => host.AddAsset(container, classId, baseField, requestedPathId);

    public void RegisterAssetForLoad(AssetContainer container, long pathId, string containerKey)
        => host.RegisterAssetForLoad(container, pathId, containerKey);

    public string? CacheAddedSource(string subfolder, string fileName, string sourcePath)
        => host.CacheAddedSource(subfolder, fileName, sourcePath);

    public AssetTypeValueField CreateArrayElementTemplate(AssetTypeValueField arrayField)
        => host.CreateArrayElementTemplate(arrayField);

    public void RecordAddedAsset(AddedAssetRecord record)
        => host.RecordAddedAsset(record);

    public void Log(string message) => host.Log(message);
}

public interface IPatchOp
{
    AssetAddress Target { get; }
    string Description { get; }
    void Verify(PatchVerifyContext context);
    void Apply(PatchApplyContext context);
}

internal interface IRelativeFieldOp
{
    string Describe(string prefix);
    void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context);
    void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context);
}

internal sealed class RelativeSetFieldOp : IRelativeFieldOp
{
    private readonly FieldPath path;
    private readonly Type valueType;
    private readonly object? value;
    private readonly bool hasExpected;
    private readonly object? expected;

    public RelativeSetFieldOp(FieldPath path, Type valueType, object? value, bool hasExpected, object? expected)
    {
        this.path = path;
        this.valueType = valueType;
        this.value = value;
        this.hasExpected = hasExpected;
        this.expected = expected;
    }

    public string Describe(string prefix) => $"{prefix}{path.ToDisplayPath()} = {value ?? "null"}";

    public void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, path);
        object? actual = FieldValueCodec.ReadRaw(field, valueType, path.ToDisplayPath());
        if (hasExpected)
        {
            object? normalizedExpected = NormalizeComparable(valueType, expected);
            if (!Equals(actual, normalizedExpected))
            {
                throw new ModPatchException(
                    $"{context.Target} field '{path.ToDisplayPath()}' is '{actual}' but '{expected}' was expected (different game version?).");
            }
        }
    }

    public void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, path);
        if (hasExpected)
        {
            object? actual = FieldValueCodec.ReadRaw(field, valueType, path.ToDisplayPath());
            object? normalizedExpected = NormalizeComparable(valueType, expected);
            if (!Equals(actual, normalizedExpected))
            {
                throw new ModPatchException(
                    $"{context.Target} field '{path.ToDisplayPath()}' is '{actual}' but '{expected}' was expected.");
            }
        }
        FieldValueCodec.WriteRaw(field, valueType, value, path.ToDisplayPath());
    }

    private static object? NormalizeComparable(Type valueType, object? raw)
    {
        if (valueType == typeof(sbyte) || valueType == typeof(byte) ||
            valueType == typeof(short) || valueType == typeof(ushort) ||
            valueType == typeof(int) || valueType == typeof(uint) ||
            valueType == typeof(long))
            return Convert.ToInt64(raw);

        if (valueType == typeof(ulong))
            return Convert.ToUInt64(raw);

        return raw;
    }
}

internal sealed class RelativeUpdateFieldOp<TField> : IRelativeFieldOp
{
    private readonly FieldPath path;
    private readonly Func<TField, TField> transform;

    public RelativeUpdateFieldOp(FieldPath path, Func<TField, TField> transform)
    {
        this.path = path;
        this.transform = transform ?? throw new ArgumentNullException(nameof(transform));
    }

    public string Describe(string prefix) => $"{prefix}{path.ToDisplayPath()} (update)";

    public void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, path);
        // Intentionally side-effect-free: validates field existence and scalar type without invoking user transform.
        FieldValueCodec.VerifyTypeCompatible(field, typeof(TField), path.ToDisplayPath());
    }

    public void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, path);
        TField current = FieldValueCodec.Read<TField>(field, path.ToDisplayPath());
        TField updated = transform(current);
        FieldValueCodec.Write(field, updated, path.ToDisplayPath());
    }
}

internal sealed class RelativeSetRefOp : IRelativeFieldOp
{
    private readonly FieldPath path;
    private readonly AssetAddress referencedAsset;

    public RelativeSetRefOp(FieldPath path, AssetAddress referencedAsset)
    {
        this.path = path;
        this.referencedAsset = referencedAsset;
    }

    public string Describe(string prefix) => $"{prefix}{path.ToDisplayPath()} -> {referencedAsset}";

    public void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context)
    {
        AssetTypeValueField pptr = FieldPath.Navigate(scopeRoot, path);
        if (pptr["m_FileID"].IsDummy || pptr["m_PathID"].IsDummy)
            throw new ModPatchException($"Field '{path.ToDisplayPath()}' on {context.Target} is not a Unity PPtr reference.");

        if (!context.AssetExists(referencedAsset))
            throw new ModPatchException($"Referenced target asset not found: {referencedAsset}.");

        _ = context.ResolveFileId(context.Target.Container, referencedAsset.Container);
    }

    public void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context)
    {
        AssetTypeValueField pptr = FieldPath.Navigate(scopeRoot, path);
        AssetTypeValueField fileIdField = pptr["m_FileID"];
        AssetTypeValueField pathIdField = pptr["m_PathID"];
        if (fileIdField.IsDummy || pathIdField.IsDummy)
            throw new ModPatchException($"Field '{path.ToDisplayPath()}' on {context.Target} is not a Unity PPtr reference.");

        int fileId = context.ResolveFileId(context.Target.Container, referencedAsset.Container);
        FieldValueCodec.WriteInt64(fileIdField, fileId);
        FieldValueCodec.WriteInt64(pathIdField, referencedAsset.PathId);
    }
}

internal sealed class RelativeRawEditOp : IRelativeFieldOp
{
    private readonly string dotPath;
    private readonly Action<AssetTypeValueField> apply;
    private readonly Action<AssetTypeValueField>? verify;

    public RelativeRawEditOp(string dotPath, Action<AssetTypeValueField> apply, Action<AssetTypeValueField>? verify)
    {
        this.dotPath = dotPath ?? string.Empty;
        this.apply = apply ?? throw new ArgumentNullException(nameof(apply));
        this.verify = verify;
    }

    public string Describe(string prefix) => $"{prefix}{(dotPath.Length == 0 ? "<self>" : dotPath)} (raw edit)";

    public void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, dotPath);
        verify?.Invoke(field);
    }

    public void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context)
    {
        AssetTypeValueField field = FieldPath.Navigate(scopeRoot, dotPath);
        apply(field);
    }
}

internal sealed class RelativeForEachOp : IRelativeFieldOp
{
    private readonly FieldPath arrayPath;
    private readonly IReadOnlyList<IRelativeFieldOp>? staticOps;
    private readonly Func<int, IReadOnlyList<IRelativeFieldOp>>? indexedOpsFactory;

    public RelativeForEachOp(FieldPath arrayPath, IReadOnlyList<IRelativeFieldOp> staticOps)
    {
        this.arrayPath = arrayPath;
        this.staticOps = staticOps;
    }

    public RelativeForEachOp(FieldPath arrayPath, Func<int, IReadOnlyList<IRelativeFieldOp>> indexedOpsFactory)
    {
        this.arrayPath = arrayPath;
        this.indexedOpsFactory = indexedOpsFactory;
    }

    public string Describe(string prefix) => $"{prefix}{arrayPath.ToDisplayPath()}[*] (for-each)";

    public void Verify(AssetTypeValueField scopeRoot, PatchVerifyContext context)
    {
        AssetTypeValueField targetField = FieldPath.Navigate(scopeRoot, arrayPath);
        AssetTypeValueField arrayField = FieldPath.UnwrapArray(targetField, arrayPath.ToDisplayPath());
        int count = arrayField.Children.Count;

        if (staticOps != null)
        {
            if (count > 0)
            {
                AssetTypeValueField first = arrayField.Children[0];
                foreach (IRelativeFieldOp op in staticOps)
                    op.Verify(first, context);
            }
            return;
        }

        if (indexedOpsFactory != null)
        {
            for (int i = 0; i < count; i++)
            {
                AssetTypeValueField element = arrayField.Children[i];
                IReadOnlyList<IRelativeFieldOp> ops = indexedOpsFactory(i);
                foreach (IRelativeFieldOp op in ops)
                    op.Verify(element, context);
            }
        }
    }

    public void Apply(AssetTypeValueField scopeRoot, PatchApplyContext context)
    {
        AssetTypeValueField targetField = FieldPath.Navigate(scopeRoot, arrayPath);
        AssetTypeValueField arrayField = FieldPath.UnwrapArray(targetField, arrayPath.ToDisplayPath());
        int count = arrayField.Children.Count;

        for (int i = 0; i < count; i++)
        {
            AssetTypeValueField element = arrayField.Children[i];
            IReadOnlyList<IRelativeFieldOp> ops = staticOps ?? indexedOpsFactory!(i);
            foreach (IRelativeFieldOp op in ops)
                op.Apply(element, context);
        }
    }
}

internal sealed class RelativePatchOpAdapter : IPatchOp
{
    private readonly IRelativeFieldOp inner;

    public AssetAddress Target { get; }
    public string Description => inner.Describe($"{Target.DisplayLocation} #{Target.PathId} ");

    public RelativePatchOpAdapter(AssetAddress target, IRelativeFieldOp inner)
    {
        Target = target;
        this.inner = inner;
    }

    public void Verify(PatchVerifyContext context)
    {
        context.EnsureTargetAssetExists();
        AssetTypeValueField root = context.GetRootField();
        inner.Verify(root, context);
    }

    public void Apply(PatchApplyContext context)
    {
        AssetTypeValueField root = context.GetRootField();
        inner.Apply(root, context);
        context.MarkDirty();
    }
}
