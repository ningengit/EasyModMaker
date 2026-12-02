using Iced.Intel;
using Il2CppStudio.Core.Registration;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public class X64StringLiteralScannerTests
{
    const ulong ImageBase = 0x1_8000_0000UL;
    const ulong FuncVa = 0x1_8001_0000UL;

    sealed class ByteCodeWriter : CodeWriter
    {
        public readonly List<byte> Bytes = new();
        public override void WriteByte(byte value) => Bytes.Add(value);
    }

    sealed class RipAssembler
    {
        readonly List<byte> _bytes = new();
        ulong _ip = FuncVa;

        public void Emit(Action<Assembler> build)
        {
            var asm = new Assembler(64);
            build(asm);
            var w = new ByteCodeWriter();
            asm.Assemble(w, _ip);
            _bytes.AddRange(w.Bytes);
            _ip += (ulong)w.Bytes.Count;
        }

        public void EmitRip32(ulong targetVa, params byte[] prefix)
        {
            int insnLen = prefix.Length + 4;
            int disp = checked((int)((long)targetVa - (long)(_ip + (ulong)insnLen)));
            _bytes.AddRange(prefix);
            _bytes.Add((byte)(disp & 0xFF));
            _bytes.Add((byte)((disp >> 8) & 0xFF));
            _bytes.Add((byte)((disp >> 16) & 0xFF));
            _bytes.Add((byte)((disp >> 24) & 0xFF));
            _ip += (ulong)insnLen;
        }

        public byte[] ToArray() => _bytes.ToArray();
    }

    static byte[] Assemble(Action<RipAssembler> build)
    {
        var a = new RipAssembler();
        build(a);
        return a.ToArray();
    }

    [Fact]
    public void ScanCodeBytes_DirectRipLoad_AndPrologueLeaInit_CountsOnlyActualLoad()
    {
        const ulong slotVa = 0x1_8050_1200UL;

        byte[] code = Assemble(a =>
        {
            // Prologue passes &slotVa via LEA to init helper (must NOT emit!)
            a.EmitRip32(slotVa, 0x48, 0x8D, 0x0D); // lea rcx, [rip+disp32]
            a.Emit(c => c.call(FuncVa + 0x500));
            // Actual ldstr load after init
            a.EmitRip32(slotVa, 0x48, 0x8B, 0x0D); // mov rcx, [rip+disp32]
            a.Emit(c => c.ret());
        });

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [slotVa] = new MetadataUsage(slotVa, MetadataUsageKind.StringLiteral, 42),
        };

        var hits = X64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            _ => (false, 0UL),
            idx => idx == 42 ? "HelloX64" : null,
            methodIndex: 9,
            methodRva: FuncVa - ImageBase);

        Assert.Single(hits);
        Assert.False(hits[0].ViaGot);
        Assert.Equal(42, hits[0].StringLiteralIndex);
        Assert.Equal("HelloX64", hits[0].Value);
        Assert.Equal(slotVa, hits[0].SlotVa);
        Assert.Equal(slotVa - ImageBase, hits[0].SlotRva);
    }

    [Fact]
    public void ScanCodeBytes_LeaPropagation_MovCopy_ClobberOnCall_AndCalleeSavedPreserved()
    {
        const ulong gotSlot = 0x1_8050_2000UL;
        const ulong slotA = 0x1_8060_0100UL;
        const ulong slotB = 0x1_8060_0200UL;

        byte[] code = Assemble(a =>
        {
            // 1. Callee-saved RBX loads .got entry containing &slotA, copied to R12, survives call
            a.EmitRip32(gotSlot, 0x48, 0x8B, 0x1D); // mov rbx, [rip+disp32]
            a.Emit(c =>
            {
                c.mov(r12, rbx);
                c.call(FuncVa + 0x600);
                c.mov(rcx, __[r12]); // deref &slotA -> emits (ViaGot = true)
            });

            // 2. Caller-saved RCX gets &slotB via LEA, clobbered by call, so subsequent mov rdx, [rcx] does NOT emit
            a.EmitRip32(slotB, 0x48, 0x8D, 0x0D); // lea rcx, [rip+disp32]
            a.Emit(c =>
            {
                c.call(FuncVa + 0x600);
                c.mov(rdx, __[rcx]);
            });

            // 3. Direct push qword ptr [slotB] -> emits (ViaGot = false)
            a.EmitRip32(slotB, 0xFF, 0x35); // push qword ptr [rip+disp32]
            a.Emit(c =>
            {
                c.pop(rax);
                c.ret();
            });
        });

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [slotA] = new MetadataUsage(slotA, MetadataUsageKind.StringLiteral, 10),
            [slotB] = new MetadataUsage(slotB, MetadataUsageKind.StringLiteral, 11),
        };

        var hits = X64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            addr => addr == gotSlot ? (true, slotA) : (false, 0UL),
            idx => idx switch { 10 => "LitA", 11 => "LitB", _ => null },
            methodIndex: 15,
            methodRva: FuncVa - ImageBase);

        Assert.Equal(2, hits.Count);

        Assert.True(hits[0].ViaGot);
        Assert.Equal(10, hits[0].StringLiteralIndex);
        Assert.Equal("LitA", hits[0].Value);

        Assert.False(hits[1].ViaGot);
        Assert.Equal(11, hits[1].StringLiteralIndex);
        Assert.Equal("LitB", hits[1].Value);
    }

    [Fact]
    public void ScanCodeBytes_WriteToRipSlotOrOverwriteLow32Register_DoesNotFalseEmit()
    {
        const ulong slotVa = 0x1_8050_3000UL;

        byte[] code = Assemble(a =>
        {
            // Writing to [slotVa] is a store, not a load
            a.EmitRip32(slotVa, 0x48, 0x89, 0x05); // mov [rip+disp32], rax
            // LEA slotVa into rbx, then overwrite ebx (zeroes upper 32 bits -> clobbers rbx)
            a.EmitRip32(slotVa, 0x48, 0x8D, 0x1D); // lea rbx, [rip+disp32]
            a.Emit(c =>
            {
                c.xor(ebx, ebx);
                c.mov(rax, __[rbx]);
                c.ret();
            });
        });

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [slotVa] = new MetadataUsage(slotVa, MetadataUsageKind.StringLiteral, 5),
        };

        var hits = X64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            _ => (false, 0UL),
            _ => "ShouldNotHit",
            methodIndex: 1,
            methodRva: FuncVa - ImageBase);

        Assert.Empty(hits);
    }

    [Fact]
    public void ScanCodeBytes_ElfSystemVAbi_ClobbersRdiRsiOnCall_PreservesRbxR12()
    {
        const ulong gotSlot = 0x1_8050_4000UL;
        const ulong slotSysV = 0x1_8060_1000UL;

        byte[] code = Assemble(a =>
        {
            // Callee-saved RBX loads ELF .got pointer &slotSysV, copied to R12, survives call
            a.EmitRip32(gotSlot, 0x48, 0x8B, 0x1D); // mov rbx, [rip+disp32]
            a.Emit(c => c.mov(r12, rbx));
            // Caller-saved RDI/RSI hold &slotSysV in System V ABI, must be clobbered by call
            a.EmitRip32(slotSysV, 0x48, 0x8D, 0x3D); // lea rdi, [rip+disp32]
            a.EmitRip32(slotSysV, 0x48, 0x8D, 0x35); // lea rsi, [rip+disp32]
            a.Emit(c =>
            {
                c.call(FuncVa + 0x700);
                c.mov(rax, __[rdi]); // must NOT emit when systemVAbi == true
                c.mov(rcx, __[rsi]); // must NOT emit when systemVAbi == true
                c.mov(rdx, __[r12]); // MUST emit (ViaGot = true)
                c.ret();
            });
        });

        var usages = new Dictionary<ulong, MetadataUsage>
        {
            [slotSysV] = new MetadataUsage(slotSysV, MetadataUsageKind.StringLiteral, 77),
        };

        var hits = X64StringLiteralScanner.ScanCodeBytes(
            code,
            FuncVa,
            ImageBase,
            usages,
            addr => addr == gotSlot ? (true, slotSysV) : (false, 0UL),
            idx => idx == 77 ? "ElfGotLiteral" : null,
            methodIndex: 25,
            methodRva: FuncVa - ImageBase,
            systemVAbi: true);

        Assert.Single(hits);
        Assert.True(hits[0].ViaGot);
        Assert.Equal(77, hits[0].StringLiteralIndex);
        Assert.Equal("ElfGotLiteral", hits[0].Value);
    }
}
