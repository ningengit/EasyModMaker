using System.Buffers.Binary;
using System.Text;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>
/// Minimal, format-preserving cleaner for compiled Android binary XML (AXML) manifests.
/// Strips split-APK enforcement attributes on merged bundles so they install standalone
/// without modifying application/activity declarations.
/// </summary>
internal static class AxmlManifestCleaner
{
    const ushort ChunkXmlFile = 0x0003;
    const ushort ChunkStringPool = 0x0001;
    const ushort ChunkResourceMap = 0x0180;
    const ushort ChunkStartElement = 0x0102;

    const uint AttrName = 0x01010003;               // android:name
    const uint AttrValue = 0x01010024;              // android:value
    const uint AttrIsSplitRequired = 0x01010591;    // android:isSplitRequired
    const uint AttrRequiredSplitTypes = 0x0101064e; // android:requiredSplitTypes
    const uint AttrSplitTypes = 0x0101064f;         // android:splitTypes

    public static string? TryReadPackageName(ReadOnlySpan<byte> axml)
    {
        if (axml.Length < 8 || BinaryPrimitives.ReadUInt16LittleEndian(axml) != ChunkXmlFile)
            return null;

        ushort fileHdrSize = BinaryPrimitives.ReadUInt16LittleEndian(axml.Slice(2, 2));
        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(axml.Slice(4, 4));
        if (declaredSize > axml.Length || fileHdrSize < 8)
            return null;

        List<string> strings = new();
        int pos = fileHdrSize;
        while (pos + 8 <= declaredSize)
        {
            ushort ctype = BinaryPrimitives.ReadUInt16LittleEndian(axml.Slice(pos, 2));
            ushort chdr = BinaryPrimitives.ReadUInt16LittleEndian(axml.Slice(pos + 2, 2));
            uint csz = BinaryPrimitives.ReadUInt32LittleEndian(axml.Slice(pos + 4, 4));
            if (csz < 8 || pos + csz > declaredSize)
                return null;

            var chunk = axml.Slice(pos, (int)csz);
            if (ctype == ChunkStringPool)
            {
                strings = ReadStringPool(chunk, chdr);
            }
            else if (ctype == ChunkStartElement && chdr + 20 <= chunk.Length)
            {
                uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(chdr + 4, 4));
                string elemName = nameIdx < strings.Count ? strings[(int)nameIdx] : "";
                if (elemName == "manifest")
                {
                    ushort attrStart = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 8, 2));
                    ushort attrSize = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 10, 2));
                    ushort attrCount = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 12, 2));
                    int attrTableOffset = chdr + attrStart;
                    if (attrTableOffset + attrCount * attrSize > chunk.Length)
                        return null;

                    for (int i = 0; i < attrCount; i++)
                    {
                        int off = attrTableOffset + i * attrSize;
                        uint attrNameIdx = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(off + 4, 4));
                        string attrName = attrNameIdx < strings.Count ? strings[(int)attrNameIdx] : "";
                        if (attrName != "package") continue;

                        int rawValIdx = BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(off + 8, 4));
                        byte dataType = chunk[off + 15];
                        int dataVal = BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(off + 16, 4));
                        if (rawValIdx >= 0 && rawValIdx < strings.Count)
                            return strings[rawValIdx];
                        if (dataType == 3 && dataVal >= 0 && dataVal < strings.Count)
                            return strings[dataVal];
                        return null;
                    }
                    return null;
                }
            }

            pos += (int)csz;
        }
        return null;
    }

    public static byte[] CleanSplitRequirements(byte[] axml)
    {
        if (axml.Length < 8 || BinaryPrimitives.ReadUInt16LittleEndian(axml) != ChunkXmlFile)
            throw new InvalidDataException("Not a valid binary AndroidManifest.xml (missing AXML header 0x0003).");

        ushort fileHdrSize = BinaryPrimitives.ReadUInt16LittleEndian(axml.AsSpan(2));
        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(axml.AsSpan(4));
        if (declaredSize > axml.Length || fileHdrSize < 8)
            throw new InvalidDataException($"Corrupt AXML header: declaredSize={declaredSize}, len={axml.Length}.");

        List<string> strings = new();
        List<uint> resIds = new();

        using var ms = new MemoryStream(axml.Length);
        ms.Write(axml, 0, fileHdrSize);

        int pos = fileHdrSize;
        while (pos < declaredSize)
        {
            if (pos + 8 > declaredSize)
                throw new InvalidDataException($"Truncated AXML chunk header at 0x{pos:X}.");

            ushort ctype = BinaryPrimitives.ReadUInt16LittleEndian(axml.AsSpan(pos));
            ushort chdr = BinaryPrimitives.ReadUInt16LittleEndian(axml.AsSpan(pos + 2));
            uint csz = BinaryPrimitives.ReadUInt32LittleEndian(axml.AsSpan(pos + 4));
            if (csz < 8 || pos + csz > declaredSize)
                throw new InvalidDataException($"Invalid AXML chunk 0x{ctype:X4} size {csz} at 0x{pos:X}.");

            var chunkSpan = axml.AsSpan(pos, (int)csz);

            if (ctype == ChunkStringPool)
            {
                strings = ReadStringPool(chunkSpan, chdr);
                ms.Write(chunkSpan);
            }
            else if (ctype == ChunkResourceMap)
            {
                int count = ((int)csz - chdr) / 4;
                resIds = new List<uint>(count);
                for (int i = 0; i < count; i++)
                    resIds.Add(BinaryPrimitives.ReadUInt32LittleEndian(chunkSpan.Slice(chdr + i * 4, 4)));
                ms.Write(chunkSpan);
            }
            else if (ctype == ChunkStartElement)
            {
                byte[] updated = ProcessStartElement(chunkSpan, chdr, strings, resIds);
                ms.Write(updated);
            }
            else
            {
                ms.Write(chunkSpan);
            }

            pos += (int)csz;
        }

        byte[] result = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)result.Length);
        ValidateChunkStream(result);
        return result;
    }

    static byte[] ProcessStartElement(ReadOnlySpan<byte> chunk, ushort chdr, List<string> strings, List<uint> resIds)
    {
        uint nameIdx = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(chdr + 4, 4));
        string elemName = nameIdx < strings.Count ? strings[(int)nameIdx] : "";

        ushort attrStart = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 8, 2));
        ushort attrSize = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 10, 2));
        ushort attrCount = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 12, 2));
        ushort idIndex = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 14, 2));
        ushort classIndex = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 16, 2));
        ushort styleIndex = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(chdr + 18, 2));

        int attrTableOffset = chdr + attrStart;
        if (attrTableOffset + attrCount * attrSize > chunk.Length)
            throw new InvalidDataException($"AXML attributes out of bounds on <{elemName}>.");

        if (elemName == "manifest" && attrCount > 0)
        {
            var keep = new List<int>(attrCount);
            for (int i = 0; i < attrCount; i++)
            {
                int off = attrTableOffset + i * attrSize;
                uint attrNameIdx = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(off + 4, 4));
                uint rid = attrNameIdx < resIds.Count ? resIds[(int)attrNameIdx] : 0;
                string attrName = attrNameIdx < strings.Count ? strings[(int)attrNameIdx] : "";
                if (rid is AttrRequiredSplitTypes or AttrSplitTypes or AttrIsSplitRequired
                    || attrName is "isSplitRequired" or "requiredSplitTypes" or "splitTypes")
                    continue;
                keep.Add(i);
            }

            if (keep.Count != attrCount)
            {
                int removed = attrCount - keep.Count;
                int newLen = chunk.Length - removed * attrSize;
                byte[] copy = new byte[newLen];

                chunk.Slice(0, attrTableOffset).CopyTo(copy);
                for (int newIdx = 0; newIdx < keep.Count; newIdx++)
                {
                    int oldOff = attrTableOffset + keep[newIdx] * attrSize;
                    chunk.Slice(oldOff, attrSize).CopyTo(copy.AsSpan(attrTableOffset + newIdx * attrSize));
                }

                int tailSrc = attrTableOffset + attrCount * attrSize;
                int tailDst = attrTableOffset + keep.Count * attrSize;
                if (tailSrc < chunk.Length)
                    chunk.Slice(tailSrc).CopyTo(copy.AsSpan(tailDst));

                static ushort Remap1Based(ushort old1Based, List<int> kept)
                {
                    if (old1Based == 0) return 0;
                    int pos = kept.IndexOf(old1Based - 1);
                    return pos >= 0 ? (ushort)(pos + 1) : (ushort)0;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(copy.AsSpan(4, 4), (uint)newLen);
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(chdr + 12, 2), (ushort)keep.Count);
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(chdr + 14, 2), Remap1Based(idIndex, keep));
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(chdr + 16, 2), Remap1Based(classIndex, keep));
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(chdr + 18, 2), Remap1Based(styleIndex, keep));
                return copy;
            }
        }
        else if (elemName == "meta-data" && attrCount > 0)
        {
            bool isSplitsRequired = false;
            int valueAttrOff = -1;

            for (int i = 0; i < attrCount; i++)
            {
                int off = attrTableOffset + i * attrSize;
                uint attrNameIdx = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(off + 4, 4));
                uint rid = attrNameIdx < resIds.Count ? resIds[(int)attrNameIdx] : 0;
                int rawValIdx = BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(off + 8, 4));
                int dataVal = BinaryPrimitives.ReadInt32LittleEndian(chunk.Slice(off + 16, 4));
                byte dataType = chunk[off + 15];

                if (rid == AttrName)
                {
                    string? s = rawValIdx >= 0 && rawValIdx < strings.Count
                        ? strings[rawValIdx]
                        : (dataType == 3 && dataVal >= 0 && dataVal < strings.Count ? strings[dataVal] : null);
                    if (s == "com.android.vending.splits.required")
                        isSplitsRequired = true;
                }
                else if (rid == AttrValue)
                {
                    valueAttrOff = off;
                }
            }

            if (isSplitsRequired && valueAttrOff >= 0)
            {
                byte[] copy = chunk.ToArray();
                BinaryPrimitives.WriteInt32LittleEndian(copy.AsSpan(valueAttrOff + 16, 4), 0); // false
                return copy;
            }
        }

        return chunk.ToArray();
    }

    static List<string> ReadStringPool(ReadOnlySpan<byte> chunk, ushort chdr)
    {
        uint stringCount = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(8, 4));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(16, 4));
        uint stringsStart = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(20, 4));
        bool isUtf8 = (flags & (1u << 8)) != 0;

        var list = new List<string>((int)stringCount);
        int offsetsBase = chdr;
        int poolBase = (int)stringsStart;

        for (int i = 0; i < (int)stringCount; i++)
        {
            uint strRel = BinaryPrimitives.ReadUInt32LittleEndian(chunk.Slice(offsetsBase + i * 4, 4));
            int p = poolBase + (int)strRel;
            if (isUtf8)
            {
                if ((chunk[p++] & 0x80) != 0) p++;
                int u8Len = chunk[p++];
                if ((u8Len & 0x80) != 0) u8Len = ((u8Len & 0x7F) << 8) | chunk[p++];
                list.Add(Encoding.UTF8.GetString(chunk.Slice(p, u8Len)));
            }
            else
            {
                int u16Len = BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(p, 2));
                p += 2;
                if ((u16Len & 0x8000) != 0)
                {
                    u16Len = ((u16Len & 0x7FFF) << 16) | BinaryPrimitives.ReadUInt16LittleEndian(chunk.Slice(p, 2));
                    p += 2;
                }
                list.Add(Encoding.Unicode.GetString(chunk.Slice(p, u16Len * 2)));
            }
        }
        return list;
    }

    static void ValidateChunkStream(byte[] axml)
    {
        ushort hdr = BinaryPrimitives.ReadUInt16LittleEndian(axml.AsSpan(2, 2));
        uint fileSz = BinaryPrimitives.ReadUInt32LittleEndian(axml.AsSpan(4, 4));
        if (fileSz != axml.Length)
            throw new InvalidOperationException($"Cleaned AXML length mismatch: {fileSz} != {axml.Length}.");

        int pos = hdr;
        while (pos < axml.Length)
        {
            uint csz = BinaryPrimitives.ReadUInt32LittleEndian(axml.AsSpan(pos + 4, 4));
            if (csz < 8 || pos + csz > axml.Length)
                throw new InvalidOperationException($"Corrupt cleaned AXML chunk at 0x{pos:X} (size={csz}).");
            pos += (int)csz;
        }
        if (pos != axml.Length)
            throw new InvalidOperationException($"Cleaned AXML trailing bytes: {pos} != {axml.Length}.");
    }
}
