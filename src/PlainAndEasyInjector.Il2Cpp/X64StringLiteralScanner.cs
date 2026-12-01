using Iced.Intel;
using Il2CppStudio.Core.Binary;
using Il2CppStudio.Core.Metadata;
using Il2CppStudio.Core.Registration;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>
/// Lightweight x86-64 decoder built on <see cref="Iced.Intel"/> that scans an IL2CPP method's native machine code
/// for RIP-relative <c>MetadataUsageKind.StringLiteral</c> slot loads (<c>mov reg, [rip+disp32]</c>), plus indirect
/// <c>lea reg, [rip+disp32]</c> or <c>.got</c>-relative pointer loads followed by <c>mov dst, [reg]</c>.
/// </summary>
public static class X64StringLiteralScanner
{
    const int MaxMethodBytes = 4 * 1024 * 1024;

    public static IReadOnlyList<StringLiteralOccurrence> ScanCodeBytes(
        ReadOnlySpan<byte> code,
        ulong funcStartVa,
        ulong imageBase,
        IReadOnlyDictionary<ulong, MetadataUsage> metadataUsages,
        Func<ulong, (bool Ok, ulong Value)> tryReadU64,
        Func<int, string?> getStringLiteral,
        int methodIndex,
        ulong methodRva,
        bool systemVAbi = false)
    {
        var results = new List<StringLiteralOccurrence>();
        if (code.Length == 0)
            return results;

        // Tracked addresses & StringLiteral slot pointers across GPRs 0..15 (RAX..R15).
        var regAddr = new ulong?[16];
        var regSlotPtr = new MetadataUsage?[16];

        void ClearReg(int idx)
        {
            if ((uint)idx < 16u)
            {
                regAddr[idx] = null;
                regSlotPtr[idx] = null;
            }
        }

        var decoder = Decoder.Create(64, new ByteArrayCodeReader(code.ToArray()), funcStartVa);
        var infoFactory = new InstructionInfoFactory();
        ulong endVa = funcStartVa + (ulong)code.Length;

        while (decoder.IP < endVa)
        {
            decoder.Decode(out var insn);
            if (insn.IsInvalid)
            {
                Array.Clear(regAddr);
                Array.Clear(regSlotPtr);
                continue;
            }

            // 1. Call instruction: clobber ABI caller-saved registers, preserve callee-saved ones.
            if (insn.FlowControl is FlowControl.Call or FlowControl.IndirectCall)
            {
                ClearReg(0);  // RAX
                ClearReg(1);  // RCX
                ClearReg(2);  // RDX
                ClearReg(8);  // R8
                ClearReg(9);  // R9
                ClearReg(10); // R10
                ClearReg(11); // R11
                if (systemVAbi)
                {
                    ClearReg(6); // RSI
                    ClearReg(7); // RDI
                }
                continue;
            }

            // 2. LEA reg, [rip + disp32] (computes &slotVa without dereferencing — common before runtime init helpers)
            if (insn.Mnemonic == Mnemonic.Lea &&
                insn.OpCount >= 2 &&
                insn.Op0Kind == OpKind.Register &&
                insn.Op1Kind == OpKind.Memory)
            {
                int dst = MapGprIndex(insn.Op0Register);
                if (dst >= 0)
                {
                    if (insn.MemoryBase == Register.RIP && insn.MemoryIndex == Register.None)
                    {
                        ulong target = insn.IPRelativeMemoryAddress;
                        regAddr[dst] = target;
                        regSlotPtr[dst] = metadataUsages.TryGetValue(target, out var u) && u.Kind == MetadataUsageKind.StringLiteral
                            ? u
                            : null;
                    }
                    else
                    {
                        ClearReg(dst);
                    }
                }
                continue;
            }

            // 3. MOV reg, reg (64-bit register copy)
            if (insn.Mnemonic == Mnemonic.Mov &&
                insn.OpCount >= 2 &&
                insn.Op0Kind == OpKind.Register &&
                insn.Op1Kind == OpKind.Register)
            {
                int dst = MapGprIndex(insn.Op0Register);
                int src = MapGprIndex(insn.Op1Register);
                if (dst >= 0)
                {
                    if (src >= 0 && insn.Op0Register == insn.Op0Register.GetFullRegister() &&
                        insn.Op1Register == insn.Op1Register.GetFullRegister())
                    {
                        regAddr[dst] = regAddr[src];
                        regSlotPtr[dst] = regSlotPtr[src];
                    }
                    else
                    {
                        ClearReg(dst);
                    }
                }
                continue;
            }

            // 4. 64-bit MOV reg, [mem] (direct RIP-relative load OR deref of tracked &slotVa register)
            if (insn.Mnemonic == Mnemonic.Mov &&
                insn.OpCount >= 2 &&
                insn.Op0Kind == OpKind.Register &&
                insn.Op1Kind == OpKind.Memory &&
                insn.MemorySize.GetSize() == 8)
            {
                int dst = MapGprIndex(insn.Op0Register);
                if (insn.MemoryBase == Register.RIP && insn.MemoryIndex == Register.None)
                {
                    ulong ea = insn.IPRelativeMemoryAddress;
                    if (metadataUsages.TryGetValue(ea, out var directUsage) && directUsage.Kind == MetadataUsageKind.StringLiteral)
                    {
                        EmitOccurrence(results, methodIndex, funcStartVa, methodRva, imageBase, insn.IP, directUsage, getStringLiteral, viaGot: false);
                        ClearReg(dst);
                    }
                    else
                    {
                        var (ok, gotTarget) = tryReadU64(ea);
                        if (ok && dst >= 0 && metadataUsages.TryGetValue(gotTarget, out var gotUsage) && gotUsage.Kind == MetadataUsageKind.StringLiteral)
                        {
                            // Loaded &slotVa from .got/pointer table; wait for dereference [dst].
                            regAddr[dst] = gotTarget;
                            regSlotPtr[dst] = gotUsage;
                        }
                        else
                        {
                            ClearReg(dst);
                        }
                    }
                    continue;
                }

                int baseReg = MapGprIndex(insn.MemoryBase);
                if (baseReg >= 0 &&
                    insn.MemoryIndex == Register.None &&
                    insn.MemoryDisplacement64 == 0 &&
                    regSlotPtr[baseReg] is MetadataUsage slotUsage)
                {
                    EmitOccurrence(results, methodIndex, funcStartVa, methodRva, imageBase, insn.IP, slotUsage, getStringLiteral, viaGot: true);
                    ClearReg(dst);
                    continue;
                }

                ClearReg(dst);
                continue;
            }

            // 5. PUSH qword ptr [rip + disp32]
            if (insn.Mnemonic == Mnemonic.Push &&
                insn.OpCount >= 1 &&
                insn.Op0Kind == OpKind.Memory &&
                insn.MemorySize.GetSize() == 8 &&
                insn.MemoryBase == Register.RIP &&
                insn.MemoryIndex == Register.None)
            {
                ulong ea = insn.IPRelativeMemoryAddress;
                if (metadataUsages.TryGetValue(ea, out var pushUsage) && pushUsage.Kind == MetadataUsageKind.StringLiteral)
                    EmitOccurrence(results, methodIndex, funcStartVa, methodRva, imageBase, insn.IP, pushUsage, getStringLiteral, viaGot: false);
                continue;
            }

            // 6. Clobber any GPR written by other instructions (while preserving unmodified tracked GPRs across branches/stores).
            var info = infoFactory.GetInfo(in insn, InstructionInfoOptions.NoMemoryUsage);
            foreach (var used in info.GetUsedRegisters())
            {
                if (used.Access is OpAccess.Write or OpAccess.CondWrite or OpAccess.ReadWrite or OpAccess.ReadCondWrite)
                {
                    int gpr = MapGprIndex(used.Register);
                    if (gpr >= 0)
                        ClearReg(gpr);
                }
            }
        }

        return results;
    }

    public static IReadOnlyList<StringLiteralOccurrence> ScanMethod(Il2CppWorkspace ws, MethodModel method)
    {
        if (ws.AddressMap is null || ws.Registration is null)
            return Array.Empty<StringLiteralOccurrence>();

        ulong va = ws.AddressMap.GetMethodVa(method.Index);
        ulong rva = ws.AddressMap.GetMethodRva(method.Index);
        if (va == 0 || rva == 0)
            return Array.Empty<StringLiteralOccurrence>();

        var (start, end) = ws.AddressMap.GetFunctionBounds(va, MaxMethodBytes);
        if (end <= start)
            return Array.Empty<StringLiteralOccurrence>();

        ulong len64 = end - start;
        int len = len64 > (ulong)MaxMethodBytes ? MaxMethodBytes : (int)len64;
        var reader = ws.Registration.Reader;
        ReadOnlySpan<byte> code = reader.Slice(start, len);
        if (code.IsEmpty)
            return Array.Empty<StringLiteralOccurrence>();

        bool isSysV = ws.Binary?.Format == BinaryFormat.Elf;
        return ScanCodeBytes(
            code,
            start,
            reader.ImageBase,
            ws.Registration.MetadataUsages,
            addr => (reader.TryReadU64(addr, out ulong v), v),
            idx => ws.Metadata.GetStringLiteral(idx),
            method.Index,
            rva,
            isSysV);
    }

    static void EmitOccurrence(
        List<StringLiteralOccurrence> results,
        int methodIndex,
        ulong funcStartVa,
        ulong methodRva,
        ulong imageBase,
        ulong insnIp,
        MetadataUsage usage,
        Func<int, string?> getStringLiteral,
        bool viaGot)
    {
        string text = getStringLiteral(usage.Index) ?? string.Empty;
        ulong slotRva = usage.Va >= imageBase ? usage.Va - imageBase : 0;
        results.Add(new StringLiteralOccurrence(
            methodIndex, funcStartVa, methodRva, insnIp, usage.Va, slotRva, usage.Index, text, viaGot));
    }

    static int MapGprIndex(Register reg)
    {
        if (reg == Register.None) return -1;
        Register full = reg.GetFullRegister();
        return full switch
        {
            Register.RAX => 0,
            Register.RCX => 1,
            Register.RDX => 2,
            Register.RBX => 3,
            Register.RSP => 4,
            Register.RBP => 5,
            Register.RSI => 6,
            Register.RDI => 7,
            Register.R8 => 8,
            Register.R9 => 9,
            Register.R10 => 10,
            Register.R11 => 11,
            Register.R12 => 12,
            Register.R13 => 13,
            Register.R14 => 14,
            Register.R15 => 15,
            _ => -1,
        };
    }
}
