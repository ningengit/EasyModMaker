using System.Security.Cryptography;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using StbImageSharp;

namespace AssetBundleModifier.Media;

public sealed class ReplaceTextureOp : IPatchOp
{
    public AssetAddress Target { get; }
    public string PngPath { get; }
    public string Description => $"{Target.DisplayLocation} #{Target.PathId} texture <- {PngPath}";

    public ReplaceTextureOp(AssetAddress target, string pngPath)
    {
        if (string.IsNullOrWhiteSpace(pngPath))
            throw new ArgumentException("PNG path cannot be empty.", nameof(pngPath));
        Target = target;
        PngPath = pngPath;
    }

    public void Verify(PatchVerifyContext context)
    {
        context.EnsureTargetAssetExists();
        int? classId = context.TryGetAssetClassId(Target);
        if (classId.HasValue && classId.Value != (int)AssetClassID.Texture2D)
            throw new ModPatchException($"Asset {Target} has ClassId {classId.Value}, expected Texture2D (28).");

        string local = context.ResolveLocalFile(PngPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Image file not found: {local}");
    }

    public void Apply(PatchApplyContext context)
    {
        AssetTypeValueField tex = context.GetRootField();
        EncodedTexture enc = TextureImporter.Encode(tex, context.ResolveLocalFile(PngPath));

        AssetTypeValueField pathField = tex["m_StreamData.path"];
        AssetTypeValueField sizeField = tex["m_StreamData.size"];
        AssetTypeValueField offsetField = tex["m_StreamData.offset"];
        bool streamed = !pathField.IsDummy && !sizeField.IsDummy && !offsetField.IsDummy
                        && !string.IsNullOrEmpty(pathField.AsString)
                        && FieldValueCodec.ReadInt64(sizeField) > 0;

        if (streamed)
        {
            string resName = Path.GetFileName(pathField.AsString);
            long oldOffset = FieldValueCodec.ReadInt64(offsetField);
            long oldSize = FieldValueCodec.ReadInt64(sizeField);

            long newOffset = context.AppendOrReplaceResourceSlice(resName, oldOffset, oldSize, enc.Data);
            TextureImporter.SetFields(tex, enc);
            FieldValueCodec.WriteInt64(offsetField, newOffset);
            FieldValueCodec.WriteInt64(sizeField, enc.Data.Length);
        }
        else
        {
            TextureImporter.SetFields(tex, enc);
            TextureImporter.SetInline(tex, enc);
        }

        context.MarkDirty();
        context.Log("      " + enc.Summary + (streamed ? "" : "  (stored inside the assets file)"));
    }
}

public sealed class ReplaceAudioOp : IPatchOp
{
    public AssetAddress Target { get; }
    public string AudioPath { get; }
    public string Description => $"{Target.DisplayLocation} #{Target.PathId} audio <- {AudioPath}";

    public ReplaceAudioOp(AssetAddress target, string audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
            throw new ArgumentException("Audio path cannot be empty.", nameof(audioPath));
        Target = target;
        AudioPath = audioPath;
    }

    public void Verify(PatchVerifyContext context)
    {
        context.EnsureTargetAssetExists();
        int? classId = context.TryGetAssetClassId(Target);
        if (classId.HasValue && classId.Value != (int)AssetClassID.AudioClip)
            throw new ModPatchException($"Asset {Target} has ClassId {classId.Value}, expected AudioClip (83).");

        string local = context.ResolveLocalFile(AudioPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Audio file not found: {local}");
    }

    public void Apply(PatchApplyContext context)
    {
        string local = context.ResolveLocalFile(AudioPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Audio file not found: {local}");

        CachedAudioData audio = AudioConverter.LoadAndBuildFsb5(local);
        AssetTypeValueField clip = context.GetRootField();

        AssetTypeValueField Need(string path)
        {
            AssetTypeValueField f = clip[path];
            if (f.IsDummy) throw new ModPatchException($"AudioClip has no field '{path}'");
            return f;
        }

        AssetTypeValueField srcField = clip["m_Resource.m_Source"];
        if (srcField.IsDummy)
            throw new ModPatchException("This AudioClip stores audio inline (m_AudioData), which is not supported.");

        string source = srcField.AsString;
        if (string.IsNullOrEmpty(source))
            throw new ModPatchException("AudioClip has an empty m_Resource.m_Source.");

        string resName = Path.GetFileName(source);
        ulong oldOffset = Need("m_Resource.m_Offset").AsULong;
        ulong oldSize = Need("m_Resource.m_Size").AsULong;

        long newOffset = context.AppendOrReplaceResourceSlice(resName, (long)oldOffset, (long)oldSize, audio.Fsb);

        Need("m_Frequency").AsInt = audio.SampleRate;
        Need("m_Channels").AsInt = audio.Channels;
        Need("m_Length").AsFloat = (float)audio.SampleCount / audio.SampleRate;
        Need("m_CompressionFormat").AsInt = 0; // PCM
        Need("m_Resource.m_Offset").AsULong = (ulong)newOffset;
        Need("m_Resource.m_Size").AsULong = (ulong)audio.Fsb.Length;
        if (!clip["m_BitsPerSample"].IsDummy) clip["m_BitsPerSample"].AsInt = 16;
        if (!clip["m_SubsoundIndex"].IsDummy) clip["m_SubsoundIndex"].AsInt = 0;

        context.MarkDirty();
    }
}

public sealed class AddAudioOp : IPatchOp
{
    public AssetAddress Target { get; }
    public string AudioPath { get; }
    public string AssetName { get; }
    public string Description => $"{Target.DisplayLocation} +audio '{AssetName}' <- {AudioPath}";

    public AddAudioOp(AssetContainer container, string audioPath, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(audioPath))
            throw new ArgumentException("Audio path cannot be empty.", nameof(audioPath));

        AudioPath = audioPath;
        AssetName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(audioPath) : name!.Trim();
        Target = new AssetAddress(container.File, 0L, container.Inner);
    }

    public void Verify(PatchVerifyContext context)
    {
        _ = context.AssetExists(Target);
        string local = context.ResolveLocalFile(AudioPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Audio source file not found: {local}");
    }

    public void Apply(PatchApplyContext context)
    {
        string srcPath = context.ResolveLocalFile(AudioPath);
        if (!File.Exists(srcPath))
            throw new ModPatchException($"Audio file not found: {srcPath}");

        CachedAudioData audio = AudioConverter.LoadAndBuildFsb5(srcPath);
        context.FindOrCreateAudioResourceTarget(Target.Container, out string mSource, out string resName);
        long offset = context.AppendResourceBytes(resName, audio.Fsb, allowCreate: true);

        (long pathId, AssetTypeValueField clip) = context.CreateOrGetNamedAsset(Target.Container, (int)AssetClassID.AudioClip, AssetName);

        clip["m_Name"].AsString = AssetName;
        if (!clip["m_LoadType"].IsDummy) clip["m_LoadType"].AsInt = 0;
        clip["m_Channels"].AsInt = audio.Channels;
        clip["m_Frequency"].AsInt = audio.SampleRate;
        if (!clip["m_BitsPerSample"].IsDummy) clip["m_BitsPerSample"].AsInt = 16;
        clip["m_Length"].AsFloat = (float)audio.SampleCount / audio.SampleRate;
        if (!clip["m_IsTrackerFormat"].IsDummy) clip["m_IsTrackerFormat"].AsBool = false;
        if (!clip["m_Ambisonic"].IsDummy) clip["m_Ambisonic"].AsBool = false;
        if (!clip["m_SubsoundIndex"].IsDummy) clip["m_SubsoundIndex"].AsInt = 0;
        if (!clip["m_PreloadAudioData"].IsDummy) clip["m_PreloadAudioData"].AsBool = true;
        if (!clip["m_LoadInBackground"].IsDummy) clip["m_LoadInBackground"].AsBool = false;
        if (!clip["m_Legacy3D"].IsDummy) clip["m_Legacy3D"].AsBool = true;
        if (!clip["m_CompressionFormat"].IsDummy) clip["m_CompressionFormat"].AsInt = 0;
        clip["m_Resource.m_Source"].AsString = mSource;
        clip["m_Resource.m_Offset"].AsULong = (ulong)offset;
        clip["m_Resource.m_Size"].AsULong = (ulong)audio.Fsb.Length;

        AssetAddress createdAddr = new(Target.File, pathId, Target.Inner);
        context.MarkDirty(createdAddr);

        string prefix = context.Options.AddedAssetContainerPrefix.TrimEnd('/');
        context.RegisterAssetForLoad(
            Target.Container,
            pathId,
            $"{prefix}/audio/{AssetName.ToLowerInvariant()}{Path.GetExtension(srcPath).ToLowerInvariant()}");
        string? cacheRel = context.CacheAddedSource("Audio", AssetName + Path.GetExtension(srcPath), srcPath);

        context.RecordAddedAsset(new AddedAssetRecord
        {
            Name = AssetName,
            AssetName = AssetName,
            Kind = "Audio",
            File = Target.File,
            Inner = Target.Inner,
            PathId = pathId,
            CacheFile = cacheRel
        });
        context.Log($"      +{AssetName} AudioClip (#{pathId}, {audio.Channels}ch {audio.SampleRate} Hz -> {resName} @{offset})");
    }
}

public sealed class AddTextureOp : IPatchOp
{
    public AssetAddress Target { get; }
    public string PngPath { get; }
    public string AssetName { get; }
    public string Description => $"{Target.DisplayLocation} +texture '{AssetName}' <- {PngPath}";

    public AddTextureOp(AssetContainer container, string pngPath, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(pngPath))
            throw new ArgumentException("PNG path cannot be empty.", nameof(pngPath));

        PngPath = pngPath;
        AssetName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(pngPath) : name!.Trim();
        Target = new AssetAddress(container.File, 0L, container.Inner);
    }

    public void Verify(PatchVerifyContext context)
    {
        _ = context.AssetExists(Target);
        string local = context.ResolveLocalFile(PngPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Texture source file not found: {local}");
    }

    public void Apply(PatchApplyContext context)
    {
        string srcPath = context.ResolveLocalFile(PngPath);
        _ = EnsureTextureAsset(context, Target.Container, AssetName, srcPath, recordEntry: true);
    }

    internal static (long PathId, int Width, int Height, string? CacheRel) EnsureTextureAsset(
        PatchApplyContext context,
        AssetContainer container,
        string baseName,
        string pngPath,
        bool recordEntry)
    {
        if (!File.Exists(pngPath))
            throw new ModPatchException($"Image file not found: {pngPath}");

        ImageResult img;
        try
        {
            using FileStream fs = File.OpenRead(pngPath);
            img = ImageResult.FromStream(fs, ColorComponents.RedGreenBlueAlpha);
        }
        catch (Exception ex)
        {
            throw new ModPatchException($"{Path.GetFileName(pngPath)} could not be read as an image: {ex.Message}", ex);
        }

        int width = img.Width, height = img.Height;
        byte[] level0 = new byte[width * height * 4];
        int stride = width * 4;
        for (int y = 0; y < height; y++)
            Buffer.BlockCopy(img.Data, y * stride, level0, (height - 1 - y) * stride, stride);

        (long pathId, AssetTypeValueField tex) = context.CreateOrGetNamedAsset(container, (int)AssetClassID.Texture2D, baseName);

        tex["m_Name"].AsString = baseName;
        if (!tex["m_ForcedFallbackFormat"].IsDummy) tex["m_ForcedFallbackFormat"].AsInt = 4;
        if (!tex["m_DownscaleFallback"].IsDummy) tex["m_DownscaleFallback"].AsBool = false;
        if (!tex["m_IsAlphaChannelOptional"].IsDummy) tex["m_IsAlphaChannelOptional"].AsBool = false;
        FieldValueCodec.WriteInt64(tex["m_Width"], width);
        FieldValueCodec.WriteInt64(tex["m_Height"], height);
        if (!tex["m_CompleteImageSize"].IsDummy) FieldValueCodec.WriteInt64(tex["m_CompleteImageSize"], level0.Length);
        if (!tex["m_MipsStripped"].IsDummy) FieldValueCodec.WriteInt64(tex["m_MipsStripped"], 0);
        FieldValueCodec.WriteInt64(tex["m_TextureFormat"], 4); // RGBA32
        if (!tex["m_MipCount"].IsDummy) FieldValueCodec.WriteInt64(tex["m_MipCount"], 1);
        if (!tex["m_IsReadable"].IsDummy) tex["m_IsReadable"].AsBool = true;
        if (!tex["m_IsPreProcessed"].IsDummy) tex["m_IsPreProcessed"].AsBool = false;
        if (!tex["m_IgnoreMasterTextureLimit"].IsDummy) tex["m_IgnoreMasterTextureLimit"].AsBool = false;
        if (!tex["m_StreamingMipmaps"].IsDummy) tex["m_StreamingMipmaps"].AsBool = false;
        if (!tex["m_StreamingMipmapsPriority"].IsDummy) tex["m_StreamingMipmapsPriority"].AsInt = 0;
        if (!tex["m_ImageCount"].IsDummy) tex["m_ImageCount"].AsInt = 1;
        if (!tex["m_TextureDimension"].IsDummy) tex["m_TextureDimension"].AsInt = 2;
        if (!tex["m_TextureSettings"].IsDummy)
        {
            if (!tex["m_TextureSettings.m_FilterMode"].IsDummy) tex["m_TextureSettings.m_FilterMode"].AsInt = 1;
            if (!tex["m_TextureSettings.m_Aniso"].IsDummy) tex["m_TextureSettings.m_Aniso"].AsInt = 1;
            if (!tex["m_TextureSettings.m_MipBias"].IsDummy) tex["m_TextureSettings.m_MipBias"].AsFloat = 0f;
            if (!tex["m_TextureSettings.m_WrapU"].IsDummy) tex["m_TextureSettings.m_WrapU"].AsInt = 1;
            if (!tex["m_TextureSettings.m_WrapV"].IsDummy) tex["m_TextureSettings.m_WrapV"].AsInt = 1;
            if (!tex["m_TextureSettings.m_WrapW"].IsDummy) tex["m_TextureSettings.m_WrapW"].AsInt = 0;
        }
        if (!tex["m_LightmapFormat"].IsDummy) tex["m_LightmapFormat"].AsInt = 6;
        if (!tex["m_ColorSpace"].IsDummy) tex["m_ColorSpace"].AsInt = 1;
        if (!tex["m_PlatformBlob.Array"].IsDummy) tex["m_PlatformBlob.Array"].Children.Clear();
        tex["image data"].AsByteArray = level0;
        if (!tex["m_StreamData.path"].IsDummy) tex["m_StreamData.path"].AsString = "";
        if (!tex["m_StreamData.offset"].IsDummy) FieldValueCodec.WriteInt64(tex["m_StreamData.offset"], 0);
        if (!tex["m_StreamData.size"].IsDummy) FieldValueCodec.WriteInt64(tex["m_StreamData.size"], 0);

        context.MarkDirty(new AssetAddress(container.File, pathId, container.Inner));
        string prefix = context.Options.AddedAssetContainerPrefix.TrimEnd('/');
        context.RegisterAssetForLoad(container, pathId, $"{prefix}/textures/{baseName.ToLowerInvariant()}.png");
        string? cacheRel = context.CacheAddedSource("Textures", baseName + Path.GetExtension(pngPath), pngPath);

        if (recordEntry)
        {
            context.RecordAddedAsset(new AddedAssetRecord
            {
                Name = baseName,
                AssetName = baseName,
                Kind = "Texture",
                File = container.File,
                Inner = container.Inner,
                PathId = pathId,
                TexturePathId = pathId,
                CacheFile = cacheRel
            });
            context.Log($"      +{baseName} Texture2D (#{pathId}, {width}x{height} RGBA32)");
        }

        return (pathId, width, height, cacheRel);
    }
}

public sealed class AddSpriteOp : IPatchOp
{
    public AssetAddress Target { get; }
    public string PngPath { get; }
    public string AssetName { get; }
    public float PixelsPerUnit { get; }
    public string Description => $"{Target.DisplayLocation} +sprite '{AssetName}' <- {PngPath}";

    public AddSpriteOp(AssetContainer container, string pngPath, string? name = null, float pixelsPerUnit = 100f)
    {
        if (string.IsNullOrWhiteSpace(pngPath))
            throw new ArgumentException("PNG path cannot be empty.", nameof(pngPath));

        PngPath = pngPath;
        string baseName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(pngPath) : name!.Trim();
        AssetName = baseName.EndsWith("_Spr", StringComparison.OrdinalIgnoreCase) ? baseName : baseName + "_Spr";
        PixelsPerUnit = pixelsPerUnit > 0f ? pixelsPerUnit : 100f;
        Target = new AssetAddress(container.File, 0L, container.Inner);
    }

    public void Verify(PatchVerifyContext context)
    {
        _ = context.AssetExists(Target);
        string local = context.ResolveLocalFile(PngPath);
        if (!File.Exists(local))
            throw new ModPatchException($"Sprite source file not found: {local}");
    }

    public void Apply(PatchApplyContext context)
    {
        string srcPath = context.ResolveLocalFile(PngPath);
        string lookupName = AssetName.EndsWith("_Spr", StringComparison.OrdinalIgnoreCase)
            ? AssetName.Substring(0, AssetName.Length - 4)
            : AssetName;

        (long texPathId, int w, int h, string? cacheRel) =
            AddTextureOp.EnsureTextureAsset(context, Target.Container, lookupName, srcPath, recordEntry: false);

        (long pathId, AssetTypeValueField spr) = context.CreateOrGetNamedAsset(Target.Container, (int)AssetClassID.Sprite, AssetName);

        float ppu = PixelsPerUnit;
        spr["m_Name"].AsString = AssetName;
        spr["m_Rect.x"].AsFloat = 0f;
        spr["m_Rect.y"].AsFloat = 0f;
        spr["m_Rect.width"].AsFloat = w;
        spr["m_Rect.height"].AsFloat = h;
        spr["m_Offset.x"].AsFloat = 0f;
        spr["m_Offset.y"].AsFloat = 0f;
        if (!spr["m_Border.x"].IsDummy)
        {
            spr["m_Border.x"].AsFloat = 0f;
            spr["m_Border.y"].AsFloat = 0f;
            spr["m_Border.z"].AsFloat = 0f;
            spr["m_Border.w"].AsFloat = 0f;
        }
        spr["m_PixelsToUnits"].AsFloat = ppu;
        spr["m_Pivot.x"].AsFloat = 0.5f;
        spr["m_Pivot.y"].AsFloat = 0.5f;
        if (!spr["m_Extrude"].IsDummy) spr["m_Extrude"].AsUInt = 1u;
        if (!spr["m_IsPolygon"].IsDummy) spr["m_IsPolygon"].AsBool = false;

        if (!spr["m_RenderDataKey"].IsDummy)
        {
            byte[] digest;
            using (var md5 = MD5.Create())
                digest = md5.ComputeHash(Encoding.UTF8.GetBytes(AssetName));
            AssetTypeValueField keyFirst = spr["m_RenderDataKey.first"];
            for (int i = 0; i < 4; i++)
            {
                AssetTypeValueField df = keyFirst[$"data[{i}]"];
                if (!df.IsDummy) df.AsUInt = BitConverter.ToUInt32(digest, i * 4);
            }
            if (!spr["m_RenderDataKey.second"].IsDummy)
                spr["m_RenderDataKey.second"].AsLong = 21300000L;
        }

        if (!spr["m_AtlasTags.Array"].IsDummy) spr["m_AtlasTags.Array"].Children.Clear();
        if (!spr["m_SpriteAtlas.m_FileID"].IsDummy)
        {
            spr["m_SpriteAtlas.m_FileID"].AsInt = 0;
            spr["m_SpriteAtlas.m_PathID"].AsLong = 0;
        }

        AssetTypeValueField rd = spr["m_RD"];
        rd["texture.m_FileID"].AsInt = 0;
        rd["texture.m_PathID"].AsLong = texPathId;
        if (!rd["alphaTexture.m_FileID"].IsDummy)
        {
            rd["alphaTexture.m_FileID"].AsInt = 0;
            rd["alphaTexture.m_PathID"].AsLong = 0;
        }
        if (!rd["secondaryTextures.Array"].IsDummy) rd["secondaryTextures.Array"].Children.Clear();

        AssetTypeValueField subMeshes = rd["m_SubMeshes.Array"];
        subMeshes.Children.Clear();
        AssetTypeValueField sub = context.CreateArrayElementTemplate(subMeshes);
        sub["firstByte"].AsUInt = 0u;
        sub["indexCount"].AsUInt = 6u;
        sub["topology"].AsInt = 0;
        sub["baseVertex"].AsUInt = 0u;
        sub["firstVertex"].AsUInt = 0u;
        sub["vertexCount"].AsUInt = 4u;
        sub["localAABB.m_Center.x"].AsFloat = 0f;
        sub["localAABB.m_Center.y"].AsFloat = 0f;
        sub["localAABB.m_Center.z"].AsFloat = 0f;
        sub["localAABB.m_Extent.x"].AsFloat = 0f;
        sub["localAABB.m_Extent.y"].AsFloat = 0f;
        sub["localAABB.m_Extent.z"].AsFloat = 0f;
        subMeshes.Children.Add(sub);

        rd["m_IndexBuffer.Array"].AsByteArray = new byte[] { 0, 0, 1, 0, 2, 0, 2, 0, 1, 0, 3, 0 };

        AssetTypeValueField vd = rd["m_VertexData"];
        vd["m_VertexCount"].AsUInt = 4u;
        AssetTypeValueField channels = vd["m_Channels.Array"];
        while (channels.Children.Count < 14)
            channels.Children.Add(context.CreateArrayElementTemplate(channels));
        for (int i = 0; i < channels.Children.Count; i++)
        {
            AssetTypeValueField ch = channels.Children[i];
            ch["stream"].AsByte = i == 4 ? (byte)1 : (byte)0;
            ch["offset"].AsByte = 0;
            ch["format"].AsByte = 0;
            ch["dimension"].AsByte = i == 0 ? (byte)3 : (i == 4 ? (byte)2 : (byte)0);
        }

        float hx = w / (2f * ppu);
        float hy = h / (2f * ppu);
        float[] floats =
        {
            -hx,  hy, 0f,
             hx,  hy, 0f,
            -hx, -hy, 0f,
             hx, -hy, 0f,
            0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f
        };
        byte[] vbytes = new byte[floats.Length * 4];
        Buffer.BlockCopy(floats, 0, vbytes, 0, vbytes.Length);
        vd["m_DataSize"].AsByteArray = vbytes;

        if (!rd["m_Bindpose.Array"].IsDummy) rd["m_Bindpose.Array"].Children.Clear();
        rd["textureRect.x"].AsFloat = 0f;
        rd["textureRect.y"].AsFloat = 0f;
        rd["textureRect.width"].AsFloat = w;
        rd["textureRect.height"].AsFloat = h;
        rd["textureRectOffset.x"].AsFloat = 0f;
        rd["textureRectOffset.y"].AsFloat = 0f;
        rd["atlasRectOffset.x"].AsFloat = -1f;
        rd["atlasRectOffset.y"].AsFloat = -1f;
        rd["settingsRaw"].AsUInt = 0u;
        rd["uvTransform.x"].AsFloat = ppu;
        rd["uvTransform.y"].AsFloat = w * 0.5f;
        rd["uvTransform.z"].AsFloat = ppu;
        rd["uvTransform.w"].AsFloat = h * 0.5f;
        rd["downscaleMultiplier"].AsFloat = 1f;

        context.MarkDirty(new AssetAddress(Target.File, pathId, Target.Inner));
        string prefix = context.Options.AddedAssetContainerPrefix.TrimEnd('/');
        context.RegisterAssetForLoad(Target.Container, pathId, $"{prefix}/sprites/{AssetName.ToLowerInvariant()}.png");

        context.RecordAddedAsset(new AddedAssetRecord
        {
            Name = lookupName,
            AssetName = AssetName,
            Kind = "Sprite",
            File = Target.File,
            Inner = Target.Inner,
            PathId = pathId,
            TexturePathId = texPathId,
            PixelsPerUnit = ppu,
            CacheFile = cacheRel
        });
        context.Log($"      +{AssetName} Sprite (#{pathId}, tex #{texPathId}, {w}x{h})");
    }
}
