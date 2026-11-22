namespace AssetBundleModifier;

/// <summary>
/// Marker type for untyped <see cref="Handle{T}"/> instances (for example when generated type information is omitted).
/// </summary>
public sealed class RawAsset
{
    private RawAsset() { }
}

/// <summary>
/// Strongly-typed handle pointing to a specific serialized Unity asset in a file or bundle.
/// Carries zero runtime asset payload; only its <see cref="AssetAddress"/> and optional display metadata.
/// </summary>
public readonly struct Handle<T> : IEquatable<Handle<T>>
{
    public AssetAddress Address { get; }

    public string File => Address.File;
    public string? Inner => Address.Inner;
    public long PathId => Address.PathId;
    public string? ExpectedTypeName => Address.ExpectedTypeName;
    public string? ExpectedName => Address.ExpectedName;
    public AssetContainer Container => Address.Container;
    public string DisplayName { get; }
    public bool IsValid => !string.IsNullOrEmpty(Address.File);

    public Handle(
        string file,
        long pathId,
        string? inner = null,
        string? expectedTypeName = null,
        string? expectedName = null,
        string? displayName = null)
        : this(new AssetAddress(file, pathId, inner, expectedTypeName, expectedName), displayName)
    {
    }

    public Handle(AssetAddress address, string? displayName = null)
    {
        Address = address;
        DisplayName = string.IsNullOrWhiteSpace(displayName)
            ? (address.ExpectedName ?? $"#{address.PathId}")
            : displayName!.Trim();
    }

    public Handle<RawAsset> AsRaw() => new(Address, DisplayName);

    public bool Equals(Handle<T> other) => Address.Equals(other.Address);

    public override bool Equals(object? obj) => obj is Handle<T> other && Equals(other);

    public override int GetHashCode() => Address.GetHashCode();

    public static bool operator ==(Handle<T> left, Handle<T> right) => left.Equals(right);

    public static bool operator !=(Handle<T> left, Handle<T> right) => !left.Equals(right);

    public override string ToString()
        => string.IsNullOrEmpty(DisplayName) ? Address.ToString() : $"{DisplayName} @ {Address.DisplayLocation} #{Address.PathId}";
}
