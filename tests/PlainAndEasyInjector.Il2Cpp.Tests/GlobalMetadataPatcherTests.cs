using System.Buffers.Binary;
using System.Text;
using Il2CppStudio.Core.Diagnostics;
using Il2CppStudio.Core.Metadata;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class GlobalMetadataPatcherTests
{
    [Fact]
    public void PatchStringLiterals_HandlesShorterEqualLongerUnicodeAndShiftsSections()
    {
        byte[] raw = BuildSyntheticV31Metadata(
            literals: ["Alpha", "Shared", "Untouched", "Tail"],
            stringTableStrings: ["InitName", "MarkerType"]);

        byte[] patched = GlobalMetadataPatcher.PatchStringLiterals(raw, new Dictionary<int, string>
        {
            [0] = "A",             // shorter
            [1] = "123456",        // equal length
            [3] = "Grüße 🌍!",     // longer multi-byte UTF-8
        });

        string tmpPath = Path.Combine(Path.GetTempPath(), $"pae_meta_{Guid.NewGuid():N}.dat");
        try
        {
            File.WriteAllBytes(tmpPath, patched);
            var sink = new DiagnosticCollector();
            using var meta = GlobalMetadata.Load(tmpPath, sink);

            Assert.Equal("A", meta.GetStringLiteral(0));
            Assert.Equal("123456", meta.GetStringLiteral(1));
            Assert.Equal("Untouched", meta.GetStringLiteral(2));
            Assert.Equal("Grüße 🌍!", meta.GetStringLiteral(3));

            // Downstream identifier string section must still resolve intact and stay 4-byte aligned.
            Assert.Equal(0, meta.Header["stringLiteralData"].Size % 4);
            Assert.Equal(0, meta.Header["string"].Offset % 4);
            Assert.Equal("InitName", meta.GetString(0));
            Assert.Equal("MarkerType", meta.GetString("InitName".Length + 1));

            // Zero errors or structural integrity warnings in Il2CppStudio's loader.
            Assert.Empty(sink.Query(DiagnosticSeverity.Warning));
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    [Fact]
    public void PatchStringLiterals_EmptyReplacements_ReturnsEqualBytes()
    {
        byte[] raw = BuildSyntheticV31Metadata(["One", "Two"], ["Foo"]);
        byte[] patched = GlobalMetadataPatcher.PatchStringLiterals(raw, new Dictionary<int, string>());
        Assert.Equal(raw, patched);
    }

    [Fact]
    public void PatchStringLiterals_OutOfRangeIndex_Throws()
    {
        byte[] raw = BuildSyntheticV31Metadata(["OnlyOne"], ["Foo"]);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            GlobalMetadataPatcher.PatchStringLiterals(raw, new Dictionary<int, string> { [1] = "Boom" }));
    }

    static byte[] BuildSyntheticV31Metadata(string[] literals, string[] stringTableStrings)
    {
        const int headerSize = 8 + 31 * 8; // 256 bytes

        using var litTable = new MemoryStream();
        using var litData = new MemoryStream();
        Span<byte> entry = stackalloc byte[8];
        foreach (string s in literals)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[..4], (uint)utf8.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], (int)litData.Position);
            litTable.Write(entry);
            litData.Write(utf8);
        }
        while (litData.Length % 4 != 0)
            litData.WriteByte(0);

        using var stringSec = new MemoryStream();
        foreach (string id in stringTableStrings)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(id);
            stringSec.Write(utf8);
            stringSec.WriteByte(0);
        }
        while (stringSec.Length % 4 != 0)
            stringSec.WriteByte(0);

        int offLit = headerSize;
        int sizeLit = (int)litTable.Length;
        int offLitData = offLit + sizeLit;
        int sizeLitData = (int)litData.Length;
        int offStr = offLitData + sizeLitData;
        int sizeStr = (int)stringSec.Length;
        int endPos = offStr + sizeStr;

        byte[] buf = new byte[endPos];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), GlobalMetadataPatcher.ExpectedSanity);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), 31);

        // Pair 0: stringLiteral
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), offLit);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12, 4), sizeLit);
        // Pair 1: stringLiteralData
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(16, 4), offLitData);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(20, 4), sizeLitData);
        // Pair 2: string
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), offStr);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(28, 4), sizeStr);

        // Remaining sections (3..30) point cleanly at endPos with size 0.
        for (int i = 3; i < 31; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8 + i * 8, 4), endPos);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12 + i * 8, 4), 0);
        }

        litTable.ToArray().CopyTo(buf, offLit);
        litData.ToArray().CopyTo(buf, offLitData);
        stringSec.ToArray().CopyTo(buf, offStr);
        return buf;
    }
}
