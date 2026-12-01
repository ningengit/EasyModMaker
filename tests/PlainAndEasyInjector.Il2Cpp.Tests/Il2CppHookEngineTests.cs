using System.Reflection;
using System.Runtime.InteropServices;
using PlainAndEasyInjector;
using PlainAndEasyInjector.Il2Cpp.Runtime;
using Xunit;

namespace PlainAndEasyInjector.Il2Cpp.Tests;

public unsafe class Il2CppHookEngineTests
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int OrigAddFn(IntPtr self, int a, int b, IntPtr methodInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void OrigVoidFn(IntPtr self, int x, IntPtr methodInfo);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate void OrigRefFn(IntPtr self, IntPtr valPtr, IntPtr methodInfo);

    [Fact]
    public void DynamicTrampoline_BeforeSkipAndReplace_WorksForReturnValue()
    {
        int origCalls = 0;
        OrigAddFn orig = (self, a, b, mi) =>
        {
            origCalls++;
            return a + b;
        };

        var entry = new HookEntry
        {
            TypeName = "Calc",
            MethodName = "Add",
            IsStatic = false,
            ReturnType = "System.Int32",
            ReturnKind = Il2CppAbiKind.I4,
            ParamCount = 2,
            Parameters =
            [
                new ParamSpec { Name = "a", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
                new ParamSpec { Name = "b", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
            ],
            Kind = "Before",
            ArgMode = "None",
            HasSelf = false,
            ReturnsValue = true,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.ReplaceAdd),
        };

        HookSlot slot = CreateSingleHookSlot(entry, Marshal.GetFunctionPointerForDelegate(orig));
        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<IntPtr, int, int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

        int res = fn((IntPtr)0x100, 3, 4, (IntPtr)0x200);
        Assert.Equal(999, res);
        Assert.Equal(0, origCalls);
        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void DynamicTrampoline_BeforeByValueReplace_ReceivesArgsAndSkips()
    {
        int origCalls = 0;
        OrigAddFn orig = (self, a, b, mi) => { origCalls++; return a + b; };

        var entry = new HookEntry
        {
            TypeName = "Calc",
            MethodName = "Add",
            IsStatic = false,
            ReturnType = "System.Int32",
            ReturnKind = Il2CppAbiKind.I4,
            ParamCount = 2,
            Parameters =
            [
                new ParamSpec { Name = "a", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
                new ParamSpec { Name = "b", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
            ],
            Kind = "Before",
            ArgMode = "ByValue",
            HasSelf = true,
            ReturnsValue = true,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.ReplaceAddByValue),
        };

        HookSlot slot = CreateSingleHookSlot(entry, Marshal.GetFunctionPointerForDelegate(orig));
        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<IntPtr, int, int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

        int res = fn((IntPtr)0x100, 5, 6, (IntPtr)0x200);
        Assert.Equal(506, res);
        Assert.Equal(0, origCalls);
        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void DynamicTrampoline_BeforeBoolSkip_ControlsExecution()
    {
        int origCalls = 0;
        OrigVoidFn orig = (self, x, mi) => { origCalls++; };

        var entry = new HookEntry
        {
            TypeName = "Worker",
            MethodName = "Run",
            IsStatic = false,
            ReturnType = "System.Void",
            ReturnKind = Il2CppAbiKind.Void,
            ParamCount = 1,
            Parameters =
            [
                new ParamSpec { Name = "x", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
            ],
            Kind = "Before",
            ArgMode = "ByValue",
            HasSelf = false,
            ReturnsValue = true,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.SkipIfNegative),
        };

        // Call with SkipIfNegative expecting Func<bool> no-arg or Func<object, int, bool>
        entry.HasSelf = true;
        HookSlot slot = CreateSingleHookSlot(entry, Marshal.GetFunctionPointerForDelegate(orig));
        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)Marshal.GetFunctionPointerForDelegate(detour);

        fn((IntPtr)0x100, -5, (IntPtr)0x200);
        Assert.Equal(0, origCalls);

        fn((IntPtr)0x100, 5, (IntPtr)0x200);
        Assert.Equal(1, origCalls);

        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void DynamicTrampoline_BeforeDictionaryAndAfterOverride_ChainCleanly()
    {
        int capturedA = 0, capturedB = 0;
        OrigAddFn orig = (self, a, b, mi) =>
        {
            capturedA = a;
            capturedB = b;
            return a + b;
        };

        var beforeEntry = new HookEntry
        {
            TypeName = "Calc",
            MethodName = "Add",
            IsStatic = false,
            ReturnType = "System.Int32",
            ReturnKind = Il2CppAbiKind.I4,
            ParamCount = 2,
            Parameters =
            [
                new ParamSpec { Name = "a", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
                new ParamSpec { Name = "b", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
            ],
            Kind = "Before",
            ArgMode = "Dictionary",
            HasSelf = true,
            ReturnsValue = false,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.MutateArgsDict),
        };

        var afterEntry = new HookEntry
        {
            TypeName = "Calc",
            MethodName = "Add",
            IsStatic = false,
            ReturnType = "System.Int32",
            ReturnKind = Il2CppAbiKind.I4,
            ParamCount = 2,
            Parameters = beforeEntry.Parameters,
            Kind = "After",
            ArgMode = "None",
            HasSelf = true,
            ReturnsValue = true,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.DoubleResult),
        };

        HookSlot slot = Il2CppHookEngine.CreateSlot(
            beforeEntry,
            api: null,
            expectedMethodInfo: IntPtr.Zero,
            new List<HookEntry> { beforeEntry, afterEntry },
            e => (typeof(HookCallbacks).GetMethod(e.HookMethod, BindingFlags.Public | BindingFlags.Static)!, null));
        slot.OrigPtr = Marshal.GetFunctionPointerForDelegate(orig);

        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<IntPtr, int, int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

        // Input: (3, 4) -> MutateArgsDict changes a=10 -> orig(10, 4)=14 -> DoubleResult => 28
        int res = fn((IntPtr)0, 3, 4, IntPtr.Zero);
        Assert.Equal(10, capturedA);
        Assert.Equal(4, capturedB);
        Assert.Equal(28, res);

        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void DynamicTrampoline_ModifyArgs_MutatesByRefNativeParameter()
    {
        int observed = 0;
        OrigRefFn orig = (self, valPtr, mi) =>
        {
            observed = *(int*)valPtr;
            *(int*)valPtr = observed + 1;
        };

        var entry = new HookEntry
        {
            TypeName = "Box",
            MethodName = "Bump",
            IsStatic = false,
            ReturnType = "System.Void",
            ReturnKind = Il2CppAbiKind.Void,
            ParamCount = 1,
            Parameters =
            [
                new ParamSpec { Name = "v", TypeName = "System.Int32&", AbiKind = Il2CppAbiKind.ByRef, ElementKind = Il2CppAbiKind.I4, IsByRef = true },
            ],
            Kind = "Before",
            ArgMode = "ByRef",
            HasSelf = true,
            ReturnsValue = false,
            HookType = typeof(HookCallbacks).FullName!,
            HookMethod = nameof(HookCallbacks.DoubleRefArg),
        };

        HookSlot slot = CreateSingleHookSlot(entry, Marshal.GetFunctionPointerForDelegate(orig));
        Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
        var fn = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)Marshal.GetFunctionPointerForDelegate(detour);

        int localVal = 7;
        fn(IntPtr.Zero, (IntPtr)(&localVal), IntPtr.Zero);
        Assert.Equal(14, observed);
        Assert.Equal(15, localVal);

        GC.KeepAlive(orig);
        GC.KeepAlive(detour);
    }

    [Fact]
    public void MemberAccess_DelegatesToExternalBackend_AndFallsBackForManagedObjects()
    {
        var fake = new FakeMemberAccessBackend();
        MemberAccess.Backend = fake;
        try
        {
            var marker = new object();
            fake.Target = marker;

            Assert.Equal("il2cpp-value", marker.GetMember<string>("secret"));
            marker.SetMember("secret", "updated");
            Assert.Equal("updated", fake.Stored);
            Assert.Equal(42, marker.CallMethod<int>("Compute", 21));

            // Non-IL2CPP managed object falls back cleanly to standard CLR reflection.
            var managed = new SampleManaged();
            Assert.Equal(123, managed.GetMember<int>("_priv"));
        }
        finally
        {
            MemberAccess.Backend = null;
        }
    }

    [Fact]
    public void DynamicTrampoline_StringSlotGuard_SwapsInsideCallAndRestoresAfter()
    {
        IntPtr* slotCell = (IntPtr*)Marshal.AllocHGlobal(IntPtr.Size);
        IntPtr originalToken = new IntPtr(unchecked((nint)0xA0000001));
        IntPtr replacementStr = new IntPtr(0x1234_5670);
        *slotCell = originalToken;

        try
        {
            var observedInTarget = new List<IntPtr>();
            OrigAddFn orig = (self, a, b, mi) =>
            {
                observedInTarget.Add(*slotCell);
                return a + b;
            };

            var hookEntry = new HookEntry
            {
                TypeName = "Worker",
                MethodName = "Compute",
                IsStatic = false,
                ReturnType = "System.Int32",
                ReturnKind = Il2CppAbiKind.I4,
                ParamCount = 2,
                Parameters =
                [
                    new ParamSpec { Name = "a", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
                    new ParamSpec { Name = "b", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 },
                ],
                Kind = "After",
                ArgMode = "None",
                HasSelf = true,
                ReturnsValue = true,
                HookType = typeof(HookCallbacks).FullName!,
                HookMethod = nameof(HookCallbacks.DoubleResult),
            };

            HookSlot slot = CreateSingleHookSlot(hookEntry, Marshal.GetFunctionPointerForDelegate(orig));
            slot.SlotGuards.Add(new StringSlotGuard((IntPtr)slotCell, "Replaced", replacementStr));

            Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
            var fn = (delegate* unmanaged[Cdecl]<IntPtr, int, int, IntPtr, int>)Marshal.GetFunctionPointerForDelegate(detour);

            // Non-target caller before hook still sees original metadata token.
            Assert.Equal(originalToken, *slotCell);

            // Target call sees replacement pointer, restores original afterward, and After hook doubles return.
            int res = fn((IntPtr)0x100, 3, 4, (IntPtr)0x200);
            Assert.Equal(14, res);
            Assert.Single(observedInTarget);
            Assert.Equal(replacementStr, observedInTarget[0]);
            Assert.Equal(originalToken, *slotCell);

            // Subsequent call with initialized string pointer in slot also swaps and restores cleanly.
            IntPtr initializedOrigStr = new IntPtr(0x7777_8880);
            *slotCell = initializedOrigStr;
            observedInTarget.Clear();
            res = fn((IntPtr)0x100, 5, 6, (IntPtr)0x200);
            Assert.Equal(22, res);
            Assert.Equal(replacementStr, observedInTarget[0]);
            Assert.Equal(initializedOrigStr, *slotCell);

            GC.KeepAlive(orig);
            GC.KeepAlive(detour);
        }
        finally
        {
            Marshal.FreeHGlobal((IntPtr)slotCell);
        }
    }

    [Fact]
    public void StringSlotGuard_Reentrancy_RestoresOnlyOnOuterExit()
    {
        IntPtr* slotCell = (IntPtr*)Marshal.AllocHGlobal(IntPtr.Size);
        IntPtr initializedOrigStr = new IntPtr(0x5555_6660);
        IntPtr replacementStr = new IntPtr(0x2222_3330);
        *slotCell = initializedOrigStr;

        try
        {
            delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void> fn = null;
            var inside = new List<IntPtr>();
            OrigVoidFn orig = (self, depth, mi) =>
            {
                inside.Add(*slotCell);
                if (depth > 0)
                    fn(self, depth - 1, mi);
                inside.Add(*slotCell);
            };

            var slot = Il2CppHookEngine.CreateSlot(
                "Asm.dll", "", "Recurse", "Run",
                isFolded: false, isStatic: false,
                Il2CppAbiKind.Void, "System.Void",
                [new ParamSpec { Name = "depth", TypeName = "System.Int32", AbiKind = Il2CppAbiKind.I4, ElementKind = Il2CppAbiKind.I4 }],
                api: null,
                expectedMethodInfo: IntPtr.Zero,
                entries: Array.Empty<HookEntry>(),
                _ => throw new InvalidOperationException(),
                slotOverrides: null,
                libIl2CppBase: IntPtr.Zero);
            slot.OrigPtr = Marshal.GetFunctionPointerForDelegate(orig);
            slot.SlotGuards.Add(new StringSlotGuard((IntPtr)slotCell, "Replaced", replacementStr));

            Delegate detour = Il2CppHookEngine.BuildTrampolineDelegate(slot);
            fn = (delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)Marshal.GetFunctionPointerForDelegate(detour);

            fn((IntPtr)0x100, 1, (IntPtr)0x200);
            Assert.Equal([replacementStr, replacementStr, replacementStr, replacementStr], inside);
            Assert.Equal(initializedOrigStr, *slotCell);

            GC.KeepAlive(orig);
            GC.KeepAlive(detour);
        }
        finally
        {
            Marshal.FreeHGlobal((IntPtr)slotCell);
        }
    }

    static HookSlot CreateSingleHookSlot(HookEntry entry, IntPtr origPtr)
    {
        HookSlot slot = Il2CppHookEngine.CreateSlot(
            entry,
            api: null,
            expectedMethodInfo: IntPtr.Zero,
            new List<HookEntry> { entry },
            e => (typeof(HookCallbacks).GetMethod(e.HookMethod, BindingFlags.Public | BindingFlags.Static)!, null));
        slot.OrigPtr = origPtr;
        return slot;
    }

    static class HookCallbacks
    {
        public static int ReplaceAdd() => 999;
        public static int ReplaceAddByValue(object? self, int a, int b) => a * 100 + b;
        public static bool SkipIfNegative(object? self, int x) => x < 0;
        public static void MutateArgsDict(object? self, Dictionary<string, Argument> args) => args.Set("a", 10);
        public static int DoubleResult(object? self, int result) => result * 2;
        public static void DoubleRefArg(object? self, ref int v) => v *= 2;
    }

    sealed class SampleManaged
    {
#pragma warning disable CS0414
        int _priv = 123;
#pragma warning restore CS0414
    }

    sealed class FakeMemberAccessBackend : IMemberAccessBackend
    {
        public object? Target;
        public object? Stored = "il2cpp-value";

        public bool TryGetMember(object target, string name, out object? value)
        {
            if (ReferenceEquals(target, Target) && name == "secret") { value = Stored; return true; }
            value = null;
            return false;
        }

        public bool TrySetMember(object target, string name, object? value)
        {
            if (ReferenceEquals(target, Target) && name == "secret") { Stored = value; return true; }
            return false;
        }

        public bool TryGetStatic(Type type, string name, out object? value) { value = null; return false; }
        public bool TrySetStatic(Type type, string name, object? value) => false;

        public bool TryCallMethod(object target, string name, object?[] args, out object? result)
        {
            if (ReferenceEquals(target, Target) && name == "Compute") { result = Convert.ToInt32(args[0]) * 2; return true; }
            result = null;
            return false;
        }
    }
}
