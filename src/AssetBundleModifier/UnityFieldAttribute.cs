namespace AssetBundleModifier;

/// <summary>
/// Maps a C# property or field onto its exact serialized Unity TypeTree field name when the two differ.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class UnityFieldAttribute : Attribute
{
    public string SerializedName { get; }

    public UnityFieldAttribute(string serializedName)
    {
        if (string.IsNullOrWhiteSpace(serializedName))
            throw new ArgumentException("Serialized field name cannot be empty.", nameof(serializedName));

        SerializedName = serializedName.Trim();
    }
}
