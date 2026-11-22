namespace AssetBundleModifier;

/// <summary>
/// Collects strongly-typed and extensible <see cref="IPatchOp"/> operations for verification and application.
/// </summary>
public sealed class ModPlan
{
    private readonly List<IPatchOp> operations = new();

    public IReadOnlyList<IPatchOp> Operations => operations;

    public ModPlan Add(IPatchOp operation)
    {
        if (operation == null) throw new ArgumentNullException(nameof(operation));
        operations.Add(operation);
        return this;
    }

    public AssetEditor<T> Edit<T>(Handle<T> handle)
    {
        if (!handle.IsValid)
            throw new ArgumentException("Handle is default/uninitialized.", nameof(handle));

        return new AssetEditor<T>(this, handle);
    }

    public ModPlan Edit<T>(Handle<T> handle, Action<AssetEditor<T>> configure)
    {
        if (configure == null) throw new ArgumentNullException(nameof(configure));
        configure(Edit(handle));
        return this;
    }
}
