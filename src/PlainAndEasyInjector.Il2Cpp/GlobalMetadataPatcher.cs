using System.Buffers.Binary;
using System.Text;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>
/// Pure-C# patcher for IL2CPP <c>global-metadata.dat</c> string literals (versions 24–31).
/// Appends updated UTF-8 bytes to <c>stringLiteralData</c>, updates <c>stringLiteral</c> table entries,
/// and shifts downstream metadata section offsets to match.
/// </summary>
public static class GlobalMetadataPatcher
{
    public const uint ExpectedSanity = 0xFAB11BAF;

    public static byte[] PatchStringLiterals(ReadOnlySpan<byte> metadata, IReadOnlyDictionary<int, string> replacements)
    {
        if (replacements == null) throw new ArgumentNullException(nameof(replacements));
        if (metadata.Length < 24)
            throw new InvalidDataException($"global-metadata.dat is too small ({metadata.Length} bytes).");

        uint sanity = BinaryPrimitives.ReadUInt32LittleEndian(metadata[..4]);
        if (sanity != ExpectedSanity)
            throw new InvalidDataException($"Invalid global-metadata.dat magic 0x{sanity:X8}; expected 0x{ExpectedSanity:X8}.");

        int version = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(4, 4));
        if (version < 24 || version > 31)
            throw new NotSupportedException($"Unsupported global-metadata.dat version v{version}. Supported versions: 24-31.");

        int stringLiteralOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(8, 4));
        int stringLiteralSize = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(12, 4));
        int stringLiteralDataOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(16, 4));
        int stringLiteralDataSize = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(20, 4));

        int pairCount = DeterminePairCount(metadata, version, stringLiteralOffset, stringLiteralDataOffset);
        int headerSize = 8 + pairCount * 8;
        if (metadata.Length < headerSize)
            throw new InvalidDataException($"global-metadata.dat truncated before header end ({metadata.Length} < {headerSize}).");

        if (stringLiteralOffset < headerSize || stringLiteralSize < 0 || (long)stringLiteralOffset + stringLiteralSize > metadata.Length)
            throw new InvalidDataException($"Invalid stringLiteral section [{stringLiteralOffset}, +{stringLiteralSize}].");
        if (stringLiteralDataOffset < headerSize || stringLiteralDataSize < 0 || (long)stringLiteralDataOffset + stringLiteralDataSize > metadata.Length)
            throw new InvalidDataException($"Invalid stringLiteralData section [{stringLiteralDataOffset}, +{stringLiteralDataSize}].");

        int literalCount = stringLiteralSize / 8;
        foreach (int idx in replacements.Keys)
        {
            if ((uint)idx >= (uint)literalCount)
                throw new ArgumentOutOfRangeException(nameof(replacements), idx, $"String literal index {idx} out of range [0, {literalCount}).");
        }

        if (replacements.Count == 0)
            return metadata.ToArray();

        // Encode replacement UTF-8 strings deterministically by literal index.
        var encoded = new List<(int Index, byte[] Utf8, int DataIndex)>(replacements.Count);
        int cursor = stringLiteralDataSize;
        foreach (var kv in replacements.OrderBy(k => k.Key))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(kv.Value ?? string.Empty);
            encoded.Add((kv.Key, utf8, cursor));
            cursor = checked(cursor + utf8.Length);
        }

        int rawAppended = cursor - stringLiteralDataSize;
        int delta = rawAppended == 0 ? 0 : (rawAppended + 3) & ~3; // preserve 4-byte alignment of downstream sections

        int oldSldEnd = checked(stringLiteralDataOffset + stringLiteralDataSize);
        byte[] output = new byte[checked(metadata.Length + delta)];

        // Copy up to old stringLiteralData end.
        metadata[..oldSldEnd].CopyTo(output.AsSpan(0, oldSldEnd));

        // Append UTF-8 bytes (trailing alignment padding bytes remain 0).
        int writePos = oldSldEnd;
        foreach (var item in encoded)
        {
            item.Utf8.CopyTo(output.AsSpan(writePos));
            writePos += item.Utf8.Length;
        }

        // Copy everything after old stringLiteralData end shifted by +delta.
        metadata[oldSldEnd..].CopyTo(output.AsSpan(oldSldEnd + delta));

        // Update stringLiteralData size.
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(20, 4), checked(stringLiteralDataSize + delta));

        // Shift downstream section offsets in header.
        if (delta != 0)
        {
            for (int i = 0; i < pairCount; i++)
            {
                if (i == 1) continue; // stringLiteralData itself keeps its starting offset
                int pairOffset = 8 + i * 8;
                int secOff = BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(pairOffset, 4));
                if (secOff > 0 && secOff >= oldSldEnd)
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(pairOffset, 4), checked(secOff + delta));
            }
        }

        int effectiveStringLiteralOffset = stringLiteralOffset >= oldSldEnd
            ? checked(stringLiteralOffset + delta)
            : stringLiteralOffset;

        // Update Il2CppStringLiteral { uint32 Length; int32 DataIndex; } entries.
        foreach (var item in encoded)
        {
            int entryPos = effectiveStringLiteralOffset + item.Index * 8;
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(entryPos, 4), (uint)item.Utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(entryPos + 4, 4), item.DataIndex);
        }

        return output;
    }

    static int DeterminePairCount(ReadOnlySpan<byte> metadata, int version, int stringLiteralOffset, int stringLiteralDataOffset)
    {
        if (version >= 27)
            return 31; // v27-v31 header is 8 + 31*8 = 256 bytes

        // v24 has 31 (24.2+), 32, or 33 pairs depending on minor revision.
        int minOffset = int.MaxValue;
        if (stringLiteralOffset >= 248) minOffset = Math.Min(minOffset, stringLiteralOffset);
        if (stringLiteralDataOffset >= 248) minOffset = Math.Min(minOffset, stringLiteralDataOffset);
        for (int i = 2; i < 31 && 8 + i * 8 + 8 <= metadata.Length; i++)
        {
            int off = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(8 + i * 8, 4));
            int size = BinaryPrimitives.ReadInt32LittleEndian(metadata.Slice(12 + i * 8, 4));
            if (size > 0 && off >= 248)
                minOffset = Math.Min(minOffset, off);
        }

        if (minOffset != int.MaxValue && (minOffset - 8) % 8 == 0)
        {
            int pairs = (minOffset - 8) / 8;
            if (pairs is >= 31 and <= 34)
                return pairs;
        }
        return 33;
    }
}
