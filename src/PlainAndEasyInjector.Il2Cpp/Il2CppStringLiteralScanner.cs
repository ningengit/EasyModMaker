using Il2CppStudio.Core.Binary;
using Il2CppStudio.Core.Metadata;
using Il2CppStudio.Core.Workspace;

namespace PlainAndEasyInjector.Il2Cpp;

/// <summary>Architecture-dispatching string-literal scanner for IL2CPP methods.</summary>
public static class Il2CppStringLiteralScanner
{
    public static List<MethodModel> GetTargetBodies(Il2CppWorkspace ws, TypeModel declaringType, MethodModel targetMethod)
        => Arm64StringLiteralScanner.GetTargetBodies(ws, declaringType, targetMethod);

    public static IReadOnlyList<StringLiteralOccurrence> ScanMethod(Il2CppWorkspace ws, MethodModel method)
    {
        return ws.Binary?.Architecture switch
        {
            CpuArchitecture.Arm64 => Arm64StringLiteralScanner.ScanMethod(ws, method),
            CpuArchitecture.X64 => X64StringLiteralScanner.ScanMethod(ws, method),
            _ => Array.Empty<StringLiteralOccurrence>(),
        };
    }

    public static Dictionary<int, int> BuildLiteralSlotCounts(Il2CppWorkspace ws)
        => Arm64StringLiteralScanner.BuildLiteralSlotCounts(ws);

    public static Dictionary<int, HashSet<int>> BuildStringLiteralReferenceMap(Il2CppWorkspace ws)
    {
        var map = new Dictionary<int, HashSet<int>>();
        if (ws.AddressMap is null || ws.Registration is null || ws.Binary is null)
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
}
