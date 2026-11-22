namespace AssetBundleModifier;

/// <summary>
/// Thrown when an asset address, field path, baseline expectation, or media/binary edit fails validation or application.
/// </summary>
public sealed class ModPatchException : Exception
{
    public ModPatchException(string message) : base(message) { }

    public ModPatchException(string message, Exception innerException) : base(message, innerException) { }
}
