using AssetBundleModifier.Media;

namespace AssetBundleModifier;

public static class ModPlanMediaExtensions
{
    public static ModPlan ReplaceTexture<T>(this ModPlan plan, Handle<T> handle, string pngPath)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (!handle.IsValid) throw new ArgumentException("Handle is default/uninitialized.", nameof(handle));
        return plan.Add(new ReplaceTextureOp(handle.Address, pngPath));
    }

    public static ModPlan ReplaceAudio<T>(this ModPlan plan, Handle<T> handle, string audioPath)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (!handle.IsValid) throw new ArgumentException("Handle is default/uninitialized.", nameof(handle));
        return plan.Add(new ReplaceAudioOp(handle.Address, audioPath));
    }

    public static ModPlan AddAudio(this ModPlan plan, AssetContainer container, string audioPath, string? name = null)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        return plan.Add(new AddAudioOp(container, audioPath, name));
    }

    public static ModPlan AddTexture(this ModPlan plan, AssetContainer container, string pngPath, string? name = null)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        return plan.Add(new AddTextureOp(container, pngPath, name));
    }

    public static ModPlan AddSprite(this ModPlan plan, AssetContainer container, string pngPath, string? name = null, float pixelsPerUnit = 100f)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        return plan.Add(new AddSpriteOp(container, pngPath, name, pixelsPerUnit));
    }

    public static ModPlan MakeSprite(this ModPlan plan, AssetContainer container, string pngPath, string? name = null, float pixelsPerUnit = 100f)
        => AddSprite(plan, container, pngPath, name, pixelsPerUnit);
}
