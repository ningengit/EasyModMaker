using System.Buffers.Binary;
using Il2CppStudio.Core.Registration;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class Arm64StringLiteralScannerTests
{
    const ulong ImageBase = 0x1000_0000UL;
    const ulong FuncVa = 0x1010_0100UL;

    [Fact]
    public void ScanCodeBytes_GotIndirect_ExcludesPrologueInitAndSurvivesBlInCalleeSavedReg()
    {
        const ulong gotAddr = 0x1020_0C50UL;
        const ulong slotVa = 0x1030_0400UL;

        // Instruction sequence mimicking Android clang PIC IL2CPP string literal loading:
        //   +0x00: adrp x0, gotAddr
        //   +0x04: ldr  x0, [x0, #0xC50]   ; prologue loads &slot into x0 for init helper (NOT a deref!)
        //   +0x08: bl   +0x400             ; clobbers x0..x18
        //   +0x0C: adrp x20, gotAddr
        //   +0x10: ldr  x20, [x20, #0xC50] ; loads &slot into callee-saved x20
        //   +0x14: bl   +0x400             ; must preserve x20
        //   +0x18: ldr  x0, [x20, #0]      ; dereferences *slotVa -> Il2CppString* (MUST count once)
        //   +0x1C: ret
        var code = EncodeProgram(
            EncodeAdrp(0, FuncVa + 0x00, gotAddr),
            EncodeLdrUimm64(0, 0, 0xC50),
            EncodeBl(100),
            EncodeAdrp(20, FuncVa + 0x0C, gotAddr),
            EncodeLdrUimm64(20, 20, 0xC50),
            EncodeBl(100),
            EncodeLdrUimm64(0, 20, 0),
            EncodeRet());

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [slotVa] = new MetadataUsage(slotVa, MetadataUsageKind.StringLiteral, 7),
        };

        var hits = Arm64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            addr => addr == gotAddr ? (true, slotVa) : (false, 0UL),
            idx => idx == 7 ? "HelloGot" : null,
            methodIndex: 12,
            methodRva: FuncVa - ImageBase);

        Assert.Single(hits);
        Assert.True(hits[0].ViaGot);
        Assert.Equal(7, hits[0].StringLiteralIndex);
        Assert.Equal("HelloGot", hits[0].Value);
        Assert.Equal(FuncVa + 0x18, hits[0].InstructionVa);
        Assert.Equal(slotVa, hits[0].SlotVa);
    }

    [Fact]
    public void ScanCodeBytes_DirectAdrpLdrAndAdrpAddMov_RecognizedAndClobberSafe()
    {
        const ulong directSlot = 0x1025_0120UL;
        const ulong addSlot = 0x1026_0240UL;

        var code = EncodeProgram(
            // Direct ADRP + LDR
            EncodeAdrp(1, FuncVa + 0x00, directSlot),
            EncodeLdrUimm64(0, 1, 0x120),
            // ADRP + ADD + MOV X19, X2 + BL + LDR X0, [X19]
            EncodeAdrp(2, FuncVa + 0x08, addSlot),
            EncodeAddImm64(2, 2, 0x240),
            EncodeMovReg64(19, 2),
            EncodeBl(20),
            EncodeLdrUimm64(0, 19, 0),
            // Clobbered register must not emit after ADRP -> overwrite before LDR
            EncodeAdrp(3, FuncVa + 0x1C, directSlot),
            EncodeMovReg64(3, 31), // MOV X3, XZR
            EncodeLdrUimm64(0, 3, 0x120),
            EncodeRet());

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [directSlot] = new MetadataUsage(directSlot, MetadataUsageKind.StringLiteral, 1),
            [addSlot] = new MetadataUsage(addSlot, MetadataUsageKind.StringLiteral, 2),
        };

        var hits = Arm64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            _ => (false, 0UL),
            idx => idx switch { 1 => "DirectStr", 2 => "AddStr", _ => null },
            methodIndex: 5,
            methodRva: FuncVa - ImageBase);

        Assert.Equal(2, hits.Count);
        Assert.False(hits[0].ViaGot);
        Assert.Equal("DirectStr", hits[0].Value);
        Assert.True(hits[1].ViaGot);
        Assert.Equal("AddStr", hits[1].Value);
    }

    static byte[] EncodeProgram(params uint[] instructions)
    {
        byte[] bytes = new byte[instructions.Length * 4];
        for (int i = 0; i < instructions.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), instructions[i]);
        return bytes;
    }

    static uint EncodeAdrp(int rd, ulong pc, ulong target)
    {
        long pageDelta = ((long)(target & ~0xFFFUL) - (long)(pc & ~0xFFFUL)) >> 12;
        uint immlo = (uint)(pageDelta & 0x3);
        uint immhi = (uint)((pageDelta >> 2) & 0x7FFFF);
        return 0x90000000u | (immlo << 29) | (immhi << 5) | (uint)(rd & 0x1F);
    }

    static uint EncodeAddImm64(int rd, int rn, uint imm12)
        => 0x91000000u | ((imm12 & 0xFFFu) << 10) | ((uint)(rn & 0x1F) << 5) | (uint)(rd & 0x1F);

    static uint EncodeLdrUimm64(int rt, int rn, uint byteOffset)
        => 0xF9400000u | (((byteOffset / 8u) & 0xFFFu) << 10) | ((uint)(rn & 0x1F) << 5) | (uint)(rt & 0x1F);

    static uint EncodeMovReg64(int rd, int rm)
        => 0xAA0003E0u | ((uint)(rm & 0x1F) << 16) | (uint)(rd & 0x1F);

    static uint EncodeBl(int imm26)
        => 0x94000000u | ((uint)imm26 & 0x03FFFFFFu);

    static uint EncodeRet() => 0xD65F03C0u;
}
