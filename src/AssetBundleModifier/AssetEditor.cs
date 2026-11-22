using System.Linq.Expressions;
using AssetsTools.NET;

namespace AssetBundleModifier;

/// <summary>
/// Fluent editor for queueing field, reference, and element-loop operations against an asset <see cref="Handle{T}"/>.
/// </summary>
public sealed class AssetEditor<T>
{
    private readonly ModPlan plan;

    public Handle<T> Handle { get; }

    internal AssetEditor(ModPlan plan, Handle<T> handle)
    {
        this.plan = plan;
        Handle = handle;
    }

    public AssetEditor<T> Set<TField>(Expression<Func<T, TField>> selector, TField value)
    {
        FieldPath path = FieldPath.FromExpression(selector);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeSetFieldOp(path, typeof(TField), value, hasExpected: false, expected: null)));
        return this;
    }

    public AssetEditor<T> Set<TField>(Expression<Func<T, TField>> selector, TField value, TField expected)
    {
        FieldPath path = FieldPath.FromExpression(selector);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeSetFieldOp(path, typeof(TField), value, hasExpected: true, expected: expected)));
        return this;
    }

    public AssetEditor<T> Update<TField>(Expression<Func<T, TField>> selector, Func<TField, TField> transform)
    {
        FieldPath path = FieldPath.FromExpression(selector);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeUpdateFieldOp<TField>(path, transform)));
        return this;
    }

    public AssetEditor<T> SetRef<TRef>(Expression<Func<T, TRef>> selector, Handle<TRef> target)
    {
        if (!target.IsValid)
            throw new ArgumentException("Target handle is default/uninitialized.", nameof(target));

        FieldPath path = FieldPath.FromExpression(selector);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeSetRefOp(path, target.Address)));
        return this;
    }

    public AssetEditor<T> ForEach<TElement>(
        Expression<Func<T, IReadOnlyList<TElement>>> selector,
        Action<ElementEditor<TElement>> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        FieldPath arrayPath = FieldPath.FromExpression(selector);
        var childEditor = new ElementEditor<TElement>();
        configure(childEditor);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeForEachOp(arrayPath, childEditor.BuildOperations())));
        return this;
    }

    public AssetEditor<T> ForEach<TElement>(
        Expression<Func<T, IReadOnlyList<TElement>>> selector,
        Action<ElementEditor<TElement>, int> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        FieldPath arrayPath = FieldPath.FromExpression(selector);
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeForEachOp(arrayPath, index =>
            {
                var childEditor = new ElementEditor<TElement>();
                configure(childEditor, index);
                return childEditor.BuildOperations();
            })));
        return this;
    }

    public AssetEditor<T> EditRaw(
        string dotPath,
        Action<AssetTypeValueField> apply,
        Action<AssetTypeValueField>? verify = null)
    {
        plan.Add(new RelativePatchOpAdapter(
            Handle.Address,
            new RelativeRawEditOp(dotPath, apply, verify)));
        return this;
    }
}

/// <summary>
/// Fluent editor scoped to an element inside a <see cref="AssetEditor{T}.ForEach{TElement}"/> loop.
/// </summary>
public sealed class ElementEditor<TElement>
{
    private readonly List<IRelativeFieldOp> ops = new();

    internal ElementEditor() { }

    internal IReadOnlyList<IRelativeFieldOp> BuildOperations() => ops;

    public ElementEditor<TElement> Set<TField>(Expression<Func<TElement, TField>> selector, TField value)
    {
        ops.Add(new RelativeSetFieldOp(FieldPath.FromExpression(selector), typeof(TField), value, hasExpected: false, expected: null));
        return this;
    }

    public ElementEditor<TElement> Set<TField>(Expression<Func<TElement, TField>> selector, TField value, TField expected)
    {
        ops.Add(new RelativeSetFieldOp(FieldPath.FromExpression(selector), typeof(TField), value, hasExpected: true, expected: expected));
        return this;
    }

    public ElementEditor<TElement> Update<TField>(Expression<Func<TElement, TField>> selector, Func<TField, TField> transform)
    {
        ops.Add(new RelativeUpdateFieldOp<TField>(FieldPath.FromExpression(selector), transform));
        return this;
    }

    public ElementEditor<TElement> SetSelf(TElement value)
    {
        ops.Add(new RelativeSetFieldOp(FieldPath.Empty, typeof(TElement), value, hasExpected: false, expected: null));
        return this;
    }

    public ElementEditor<TElement> UpdateSelf(Func<TElement, TElement> transform)
    {
        ops.Add(new RelativeUpdateFieldOp<TElement>(FieldPath.Empty, transform));
        return this;
    }

    public ElementEditor<TElement> SetRef<TRef>(Expression<Func<TElement, TRef>> selector, Handle<TRef> target)
    {
        if (!target.IsValid)
            throw new ArgumentException("Target handle is default/uninitialized.", nameof(target));

        ops.Add(new RelativeSetRefOp(FieldPath.FromExpression(selector), target.Address));
        return this;
    }

    public ElementEditor<TElement> ForEach<TChild>(
        Expression<Func<TElement, IReadOnlyList<TChild>>> selector,
        Action<ElementEditor<TChild>> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        FieldPath arrayPath = FieldPath.FromExpression(selector);
        var nested = new ElementEditor<TChild>();
        configure(nested);
        ops.Add(new RelativeForEachOp(arrayPath, nested.BuildOperations()));
        return this;
    }

    public ElementEditor<TElement> ForEach<TChild>(
        Expression<Func<TElement, IReadOnlyList<TChild>>> selector,
        Action<ElementEditor<TChild>, int> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));

        FieldPath arrayPath = FieldPath.FromExpression(selector);
        ops.Add(new RelativeForEachOp(arrayPath, index =>
        {
            var nested = new ElementEditor<TChild>();
            configure(nested, index);
            return nested.BuildOperations();
        }));
        return this;
    }

    public ElementEditor<TElement> EditRaw(
        string dotPath,
        Action<AssetTypeValueField> apply,
        Action<AssetTypeValueField>? verify = null)
    {
        ops.Add(new RelativeRawEditOp(dotPath, apply, verify));
        return this;
    }
}
