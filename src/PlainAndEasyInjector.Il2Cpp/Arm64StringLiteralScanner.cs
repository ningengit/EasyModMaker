using System.Buffers.Binary;
using Il2CppStudio.Core.Metadata;
using Il2CppStudio.Core.Registration;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>One resolved ARM64 string literal load (<c>ldstr</c> equivalent) inside a native IL2CPP method.</summary>
public sealed record StringLiteralOccurrence(
    int MethodIndex,
    ulong MethodVa,
    ulong MethodRva,
    ulong InstructionVa,
    ulong SlotVa,
    ulong SlotRva,
    int StringLiteralIndex,
    string Value,
    bool ViaGot);

/// <summary>
/// Lightweight ARM64 decoder that scans an IL2CPP method's native machine code for <c>ADRP+LDR</c>,
/// <c>.got</c>-indirect <c>ADRP+LDR</c> + <c>LDR [reg]</c>, and <c>ADRP+ADD</c> + <c>LDR [reg]</c> sequences
/// referencing <see cref="MetadataUsageKind.StringLiteral"/> runtime metadata slots.
/// </summary>
public static class Arm64StringLiteralScanner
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
        ulong methodRva)
    {
        var results = new List<StringLiteralOccurrence>();
        if (code.Length < 4) return results;

        // Per-register tracked addresses and confirmed .got / ADRP+ADD StringLiteral slot pointers (X0..X30).
        var regAddr = new ulong?[31];
        var regSlotPtr = new MetadataUsage?[31];

        void ClearReg(int r)
        {
            if ((uint)r < 31u)
            {
                regAddr[r] = null;
                regSlotPtr[r] = null;
            }
        }

        int alignedLen = code.Length & ~3;
        for (int off = 0; off < alignedLen; off += 4)
        {
            uint insn = BinaryPrimitives.ReadUInt32LittleEndian(code.Slice(off, 4));
            ulong pc = funcStartVa + (ulong)off;

            // 1. ADRP Xd, imm
            if ((insn & 0x9F000000u) == 0x90000000u)
            {
                int rd = (int)(insn & 0x1Fu);
                long imm21 = DecodeImm21(insn);
                ulong page = unchecked((pc & ~0xFFFUL) + (ulong)(imm21 << 12));
                if (rd < 31)
                {
                    regAddr[rd] = page;
                    regSlotPtr[rd] = null;
                }
                continue;
            }

            // 2. ADR Xd, imm
            if ((insn & 0x9F000000u) == 0x10000000u)
            {
                int rd = (int)(insn & 0x1Fu);
                long imm21 = DecodeImm21(insn);
                ulong target = unchecked(pc + (ulong)imm21);
                if (rd < 31)
                {
                    regAddr[rd] = target;
                    if (metadataUsages.TryGetValue(target, out var adrUsage) && adrUsage.Kind == MetadataUsageKind.StringLiteral)
                        regSlotPtr[rd] = adrUsage;
                    else
                        regSlotPtr[rd] = null;
                }
                continue;
            }

            // 3. ADD Xd, Xn, #imm12{, LSL #12} (64-bit)
            if ((insn & 0xFF800000u) == 0x91000000u)
            {
                int rd = (int)(insn & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                if (rd < 31)
                {
                    if (rn < 31 && regAddr[rn] is ulong baseAddr)
                    {
                        uint sh = (insn >> 22) & 1u;
                        ulong imm12 = (insn >> 10) & 0xFFFu;
                        ulong target = unchecked(baseAddr + (sh != 0 ? imm12 << 12 : imm12));
                        regAddr[rd] = target;
                        if (metadataUsages.TryGetValue(target, out var addUsage) && addUsage.Kind == MetadataUsageKind.StringLiteral)
                            regSlotPtr[rd] = addUsage;
                        else
                            regSlotPtr[rd] = null;
                    }
                    else
                    {
                        ClearReg(rd);
                    }
                }
                continue;
            }

            // 4. LDR Xt, [Xn, #uimm12*8] (64-bit unsigned immediate)
            if ((insn & 0xFFC00000u) == 0xF9400000u)
            {
                int rt = (int)(insn & 0x1Fu);
                int rn = (int)((insn >> 5) & 0x1Fu);
                ulong uoff = ((insn >> 10) & 0xFFFu) * 8UL;

                if (uoff == 0 && rn < 31 && regSlotPtr[rn] is MetadataUsage slotUsage)
                {
                    // Dereferencing a confirmed StringLiteral metadata slot pointer -> actual ldstr use.
                    string text = getStringLiteral(slotUsage.Index) ?? string.Empty;
                    ulong slotRva = slotUsage.Va >= imageBase ? slotUsage.Va - imageBase : 0;
                    results.Add(new StringLiteralOccurrence(
                        methodIndex, funcStartVa, methodRva, pc, slotUsage.Va, slotRva, slotUsage.Index, text, ViaGot: true));
                    ClearReg(rt);
                }
                else if (rn < 31 && regAddr[rn] is ulong baseAddr)
                {
                    ulong ea = unchecked(baseAddr + uoff);
                    if (metadataUsages.TryGetValue(ea, out var directUsage) && directUsage.Kind == MetadataUsageKind.StringLiteral)
                    {
                        string text = getStringLiteral(directUsage.Index) ?? string.Empty;
                        ulong slotRva = directUsage.Va >= imageBase ? directUsage.Va - imageBase : 0;
                        results.Add(new StringLiteralOccurrence(
                            methodIndex, funcStartVa, methodRva, pc, directUsage.Va, slotRva, directUsage.Index, text, ViaGot: false));
                        ClearReg(rt);
                    }
                    else
                    {
                        var (ok, gotTarget) = tryReadU64(ea);
                        if (ok && rt < 31 && metadataUsages.TryGetValue(gotTarget, out var gotUsage) && gotUsage.Kind == MetadataUsageKind.StringLiteral)
                        {
                            // Loaded &slotVa from .got into Xrt (may go to init helper or deref later). Do not emit yet.
                            regAddr[rt] = gotTarget;
                            regSlotPtr[rt] = gotUsage;
                        }
                        else
                        {
                            ClearReg(rt);
                        }
                    }
                }
                else
                {
                    ClearReg(rt);
                }
                continue;
            }

            // 5. MOV Xd, Xm  (ORR Xd, XZR, Xm)
            if ((insn & 0xFFE0FFE0u) == 0xAA0003E0u)
            {
                int rd = (int)(insn & 0x1Fu);
                int rm = (int)((insn >> 16) & 0x1Fu);
                if (rd < 31)
                {
                    if (rm < 31)
                    {
                        regAddr[rd] = regAddr[rm];
                        regSlotPtr[rd] = regSlotPtr[rm];
                    }
                    else
                    {
                        ClearReg(rd);
                    }
                }
                continue;
            }

            // 6. BL / BLR: clobber caller-saved X0..X18 and X30, preserve callee-saved X19..X28.
            if ((insn & 0xFC000000u) == 0x94000000u || (insn & 0xFFFFFC1Fu) == 0xD63F0000u)
            {
                for (int r = 0; r <= 18; r++) ClearReg(r);
                ClearReg(30);
                continue;
            }

            // 7. Preserve tracked registers on control flow & pure stores; clobber destination on other writes.
            if (IsNonGprWriteInstruction(insn, out int writebackReg, out int extraLoadReg))
            {
                ClearReg(writebackReg);
                ClearReg(extraLoadReg);
                continue;
            }

            // Fallback: most other instructions write Rd/Rt in bits 4..0.
            ClearReg((int)(insn & 0x1Fu));
            // LDP / LDXP also writes Rt2 in bits 14..10.
            if (IsGprLoadPair(insn))
                ClearReg((int)((insn >> 10) & 0x1Fu));
        }

        return results;
    }

    /// <summary>
    /// Returns the native methods belonging to <paramref name="targetMethod"/>: the method itself,
    /// its async/iterator state machine <c>MoveNext</c>, and its lambdas/local functions.
    /// </summary>
    public static List<MethodModel> GetTargetBodies(Il2CppWorkspace ws, TypeModel declaringType, MethodModel targetMethod)
    {
        var result = new List<MethodModel> { targetMethod };
        var seen = new HashSet<int> { targetMethod.Index };

        string methodName = targetMethod.Name;
        string statePrefix = $"<{methodName}>d__";
        string lambdaPrefix = $"<{methodName}>b__";
        string localPrefix = $"<{methodName}>g__";

        foreach (var nested in declaringType.NestedTypes)
        {
            if (nested.Name.StartsWith(statePrefix, StringComparison.Ordinal))
            {
                foreach (var m in nested.Methods)
                {
                    if (m.Name == "MoveNext" && seen.Add(m.Index))
                        result.Add(m);
                }
            }
            else if (nested.Name == "<>c" || nested.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal))
            {
                foreach (var m in nested.Methods)
                {
                    if ((m.Name.StartsWith(lambdaPrefix, StringComparison.Ordinal) ||
                         m.Name.StartsWith(localPrefix, StringComparison.Ordinal)) && seen.Add(m.Index))
                        result.Add(m);
                }
            }
        }

        foreach (var m in declaringType.Methods)
        {
            if ((m.Name.StartsWith(lambdaPrefix, StringComparison.Ordinal) ||
                 m.Name.StartsWith(localPrefix, StringComparison.Ordinal)) && seen.Add(m.Index))
                result.Add(m);
        }

        return result;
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

        return ScanCodeBytes(
            code,
            start,
            reader.ImageBase,
            ws.Registration.MetadataUsages,
            addr => (reader.TryReadU64(addr, out ulong v), v),
            idx => ws.Metadata.GetStringLiteral(idx),
            method.Index,
            rva);
    }

    public static Dictionary<int, int> BuildLiteralSlotCounts(Il2CppWorkspace ws)
    {
        var counts = new Dictionary<int, int>();
        if (ws.Registration is null)
            return counts;

        foreach (var usage in ws.Registration.MetadataUsages.Values)
        {
            if (usage.Kind != MetadataUsageKind.StringLiteral) continue;
            counts[usage.Index] = counts.TryGetValue(usage.Index, out int n) ? n + 1 : 1;
        }
        return counts;
    }

    public static Dictionary<int, HashSet<int>> BuildStringLiteralReferenceMap(Il2CppWorkspace ws)
    {
        var map = new Dictionary<int, HashSet<int>>();
        if (ws.AddressMap is null || ws.Registration is null)
            return map;

        // Track unique VA bounds already scanned so ICF-folded methods share the scan work quickly.
        var scannedVa = new Dictionary<ulong, int[]>();
        foreach (var type in ws.Model.Types)
        {
            foreach (var method in type.Methods)
            {
                ulong va = ws.AddressMap.GetMethodVa(method.Index);
                if (va == 0) continue;

                if (!scannedVa.TryGetValue(va, out int[]? indices))
                {
                    var occs = ScanMethod(ws, method);
                    indices = occs.Count == 0
                        ? Array.Empty<int>()
                        : occs.Select(o => o.StringLiteralIndex).Distinct().ToArray();
                    scannedVa[va] = indices;
                }

                foreach (int litIdx in indices)
                {
                    if (!map.TryGetValue(litIdx, out var set))
                    {
                        set = new HashSet<int>();
                        map[litIdx] = set;
                    }
                    set.Add(method.Index);
                }
            }
        }

        return map;
    }

    static long DecodeImm21(uint insn)
    {
        long immlo = (insn >> 29) & 0x3u;
        long immhi = (insn >> 5) & 0x7FFFFu;
        long imm21 = (immhi << 2) | immlo;
        if ((imm21 & (1L << 20)) != 0)
            imm21 |= ~((1L << 21) - 1);
        return imm21;
    }

    static bool IsGprLoadPair(uint insn)
        => (insn & 0x3A400000u) == 0x28400000u && (insn & 0x04000000u) == 0;

    static bool IsNonGprWriteInstruction(uint insn, out int writebackReg, out int extraReg)
    {
        writebackReg = -1;
        extraReg = -1;

        // Branches, compares-and-branch, system/hints/barriers
        if ((insn & 0x7C000000u) == 0x14000000u || // B
            (insn & 0xFE000000u) == 0x54000000u || // B.cond
            (insn & 0x7C000000u) == 0x34000000u || // CBZ / CBNZ / TBZ / TBNZ
            (insn & 0xFE000000u) == 0xD6000000u || // BR / RET
            (insn & 0xFF800000u) == 0xD5000000u)   // hints / barriers / MSR (MRS has bit 21 set: 0xD5300000)
        {
            return true;
        }

        // Load/Store encoding group: bit 27 = 1, bit 25 = 0
        if ((insn & 0x0A000000u) == 0x08000000u)
        {
            // Vector/FP load/store (V=1 at bit 26) only writes Rn if pre/post-indexed pair/single
            if ((insn & 0x04000000u) != 0)
            {
                if (IsIndexedWriteback(insn))
                    writebackReg = (int)((insn >> 5) & 0x1Fu);
                return true;
            }

            // GPR STP (V=0, opc!=xx, L=0): (insn & 0x3A400000u) == 0x28000000u
            if ((insn & 0x3A400000u) == 0x28000000u)
            {
                if (((insn >> 23) & 0x3u) is 1 or 3) // pre- or post-index writeback
                    writebackReg = (int)((insn >> 5) & 0x1Fu);
                return true;
            }

            // GPR STR / STRB / STRH / STUR / STLR (single store: bits 29..28=11, bit 23..22=00 for opc=00; note opc=10/11 can be LDRSW/PRFM)
            if ((insn & 0x3BC00000u) == 0x39000000u || // unsigned imm store
                (insn & 0x3BE00000u) == 0x38000000u)   // unscaled/pre/post/reg store
            {
                if ((insn & 0x3BC00000u) == 0x38000000u && ((insn >> 10) & 0x3u) is 1 or 3)
                    writebackReg = (int)((insn >> 5) & 0x1Fu);
                return true;
            }
        }

        return false;
    }

    static bool IsIndexedWriteback(uint insn)
    {
        // Load/store pair pre/post-index
        if ((insn & 0x3A000000u) == 0x28000000u)
            return ((insn >> 23) & 0x3u) is 1 or 3;
        // Single pre/post-index
        if ((insn & 0x3B200000u) == 0x38000000u)
            return ((insn >> 10) & 0x3u) is 1 or 3;
        return false;
    }
}
