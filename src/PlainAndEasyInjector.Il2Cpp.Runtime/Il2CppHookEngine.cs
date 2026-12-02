using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

internal sealed unsafe class StringSlotGuard
{
    readonly object _sync = new();
    int _activeDepth;
    IntPtr _savedOriginal;
    IntPtr _replacementPtr;

    public IntPtr SlotAddress { get; }
    public string ReplacementText { get; }

    public StringSlotGuard(IntPtr slotAddress, string replacementText, IntPtr replacementPtr = default)
    {
        SlotAddress = slotAddress;
        ReplacementText = replacementText;
        _replacementPtr = replacementPtr;
    }

    public void Enter(Il2CppApi? api)
    {
        if (SlotAddress == IntPtr.Zero) return;
        lock (_sync)
        {
            if (_replacementPtr == IntPtr.Zero && api != null)
                _replacementPtr = api.NewRootedString(ReplacementText);
            if (_replacementPtr == IntPtr.Zero)
                return;

            if (_activeDepth == 0)
            {
                _savedOriginal = Volatile.Read(ref *(IntPtr*)SlotAddress);
                Volatile.Write(ref *(IntPtr*)SlotAddress, _replacementPtr);
            }
            _activeDepth++;
        }
    }

    public void Exit()
    {
        if (SlotAddress == IntPtr.Zero) return;
        lock (_sync)
        {
            if (_activeDepth <= 0) return;
            _activeDepth--;
            if (_activeDepth == 0)
            {
                Volatile.Write(ref *(IntPtr*)SlotAddress, _savedOriginal);
                _savedOriginal = IntPtr.Zero;
            }
        }
    }
}

internal sealed unsafe class HookSlot
{
    public IntPtr OrigPtr;
    public readonly IntPtr ExpectedMethodInfo;
    public readonly bool IsFolded;
    public readonly bool IsStatic;
    public readonly Il2CppAbiKind ReturnKind;
    public readonly Type ManagedReturnType;
    public readonly ParamSpec[] Parameters;
    public readonly Type? TargetClrType;
    public readonly Il2CppApi? Api;
    public readonly List<BoundHook> BeforeHooks = new();
    public readonly List<BoundHook> AfterHooks = new();
    public readonly List<StringSlotGuard> SlotGuards = new();
    public readonly string TargetDisplayName;

    public bool HasBeforeHooks => BeforeHooks.Count > 0;
    public bool HasAfterHooks => AfterHooks.Count > 0;
    public bool HasSlotGuards => SlotGuards.Count > 0;

    public HookSlot(
        string targetDisplayName,
        Il2CppApi? api,
        IntPtr expectedMethodInfo,
        bool isFolded,
        bool isStatic,
        Il2CppAbiKind returnKind,
        Type managedReturnType,
        ParamSpec[] parameters,
        Type? targetClrType)
    {
        TargetDisplayName = targetDisplayName;
        Api = api;
        ExpectedMethodInfo = expectedMethodInfo;
        IsFolded = isFolded;
        IsStatic = isStatic;
        ReturnKind = returnKind;
        ManagedReturnType = managedReturnType;
        Parameters = parameters;
        TargetClrType = targetClrType;
    }

    public void DispatchBefore(IntPtr selfPtr, object?[] rawArgs, out bool skip, out object? rawReplacement)
    {
        skip = false;
        rawReplacement = ReturnKind == Il2CppAbiKind.Void ? null : ZeroNativeBox(ReturnKind);
        _apiThreadEnsure();

        foreach (var h in BeforeHooks)
        {
            try
            {
                if (h.InvokeBefore(this, selfPtr, rawArgs, out bool hookSkip, out object? hookRepl))
                {
                    skip = true;
                    if (ReturnKind != Il2CppAbiKind.Void)
                        rawReplacement = Il2CppHookEngine.MarshalManagedToNative(hookRepl, ReturnKind, Api);
                    return;
                }
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Error($"Exception in Before hook [{h.ModLabel}] for {TargetDisplayName}: {ex}");
            }
        }
    }

    public void DispatchAfter(IntPtr selfPtr, object?[] rawArgs, ref object? rawRet)
    {
        _apiThreadEnsure();

        foreach (var h in AfterHooks)
        {
            try
            {
                rawRet = h.InvokeAfter(this, selfPtr, rawArgs, rawRet);
            }
            catch (Exception ex)
            {
                PaeAndroidLog.Error($"Exception in After hook [{h.ModLabel}] for {TargetDisplayName}: {ex}");
            }
        }
    }

    public void EnterSlotGuards()
    {
        for (int i = 0; i < SlotGuards.Count; i++)
            SlotGuards[i].Enter(Api);
    }

    public void ExitSlotGuards()
    {
        for (int i = SlotGuards.Count - 1; i >= 0; i--)
            SlotGuards[i].Exit();
    }

    void _apiThreadEnsure() => Api?.EnsureThreadAttached();

    internal static object ZeroNativeBox(Il2CppAbiKind kind) => kind switch
    {
        Il2CppAbiKind.Bool => (byte)0,
        Il2CppAbiKind.I1 => (sbyte)0,
        Il2CppAbiKind.U1 => (byte)0,
        Il2CppAbiKind.I2 => (short)0,
        Il2CppAbiKind.U2 => (ushort)0,
        Il2CppAbiKind.Char => (ushort)0,
        Il2CppAbiKind.I4 => 0,
        Il2CppAbiKind.U4 => 0u,
        Il2CppAbiKind.I8 => 0L,
        Il2CppAbiKind.U8 => 0UL,
        Il2CppAbiKind.R4 => 0f,
        Il2CppAbiKind.R8 => 0d,
        Il2CppAbiKind.UIntPtr => UIntPtr.Zero,
        _ => IntPtr.Zero,
    };
}

internal sealed class BoundHook
{
    readonly MethodInfo _method;
    readonly object? _singleton;
    readonly HookEntry _entry;
    readonly ParameterInfo[] _hookParams;

    public string ModLabel => string.IsNullOrEmpty(_entry.ModName) ? _entry.HookAssembly : _entry.ModName!;

    public BoundHook(HookEntry entry, MethodInfo method, object? singleton)
    {
        _entry = entry;
        _method = method;
        _singleton = singleton;
        _hookParams = method.GetParameters();
    }

    public bool InvokeBefore(HookSlot slot, IntPtr selfPtr, object?[] rawArgs, out bool skip, out object? replacement)
    {
        skip = false;
        replacement = null;

        if (_entry.ArgMode == "Dictionary")
        {
            var (arr, dict) = BuildDictionary(slot, rawArgs, isBefore: true);
            object?[] invokeArgs = BuildPrefixSelf(slot, selfPtr, extraSlots: 1);
            invokeArgs[^1] = dict;

            object? hookRet = InvokeUnderlying(invokeArgs);
            WriteBackDictionary(slot, arr, rawArgs, isBefore: true);
            return InterpretBeforeResult(slot, hookRet, out skip, out replacement);
        }

        if (_entry.ArgMode == "ByRef")
        {
            object?[] invokeArgs = BuildPrefixSelf(slot, selfPtr, extraSlots: slot.Parameters.Length);
            int offset = _entry.HasSelf ? 1 : 0;
            for (int i = 0; i < slot.Parameters.Length; i++)
            {
                var ps = slot.Parameters[i];
                Type clrType = _hookParams[offset + i].ParameterType;
                if (clrType.IsByRef) clrType = clrType.GetElementType()!;
                invokeArgs[offset + i] = ps.IsOut
                    ? GetDefault(clrType)
                    : Il2CppHookEngine.UnmarshalParamToManaged(rawArgs[i], ps, clrType, slot.Api);
            }

            InvokeUnderlying(invokeArgs);

            for (int i = 0; i < slot.Parameters.Length; i++)
            {
                var ps = slot.Parameters[i];
                if (ps.IsReadOnly) continue;
                WriteManagedParamBack(rawArgs, i, ps, invokeArgs[offset + i], slot.Api);
            }
            return false;
        }

        // None or ByValue
        int paramArgCount = _entry.ArgMode == "ByValue" ? slot.Parameters.Length : 0;
        object?[] args = BuildPrefixSelf(slot, selfPtr, extraSlots: paramArgCount);
        if (paramArgCount > 0)
        {
            int offset = _entry.HasSelf ? 1 : 0;
            for (int i = 0; i < paramArgCount; i++)
            {
                Type expected = _hookParams[offset + i].ParameterType;
                args[offset + i] = Il2CppHookEngine.UnmarshalParamToManaged(rawArgs[i], slot.Parameters[i], expected, slot.Api);
            }
        }

        object? ret = InvokeUnderlying(args);
        return InterpretBeforeResult(slot, ret, out skip, out replacement);
    }

    public object? InvokeAfter(HookSlot slot, IntPtr selfPtr, object?[] rawArgs, object? rawRet)
    {
        object? managedRet = slot.ReturnKind == Il2CppAbiKind.Void
            ? null
            : Il2CppHookEngine.UnmarshalNativeToManaged(rawRet, slot.ReturnKind, slot.ManagedReturnType, slot.Api);

        if (_entry.ArgMode == "Dictionary")
        {
            var (arr, dict) = BuildDictionary(slot, rawArgs, isBefore: false);
            int extra = _entry.ReturnsValue ? 2 : 1;
            object?[] invokeArgs = BuildPrefixSelf(slot, selfPtr, extraSlots: extra);
            int idx = _entry.HasSelf ? 1 : 0;
            if (_entry.ReturnsValue)
                invokeArgs[idx++] = managedRet;
            invokeArgs[idx] = dict;

            object? nextRet = InvokeUnderlying(invokeArgs);
            WriteBackDictionary(slot, arr, rawArgs, isBefore: false);
            return _entry.ReturnsValue
                ? Il2CppHookEngine.MarshalManagedToNative(nextRet, slot.ReturnKind, slot.Api)
                : rawRet;
        }

        int argCount = _entry.ArgMode == "ByValue" ? slot.Parameters.Length : 0;
        int retCount = _entry.ReturnsValue ? 1 : 0;
        object?[] args = BuildPrefixSelf(slot, selfPtr, extraSlots: retCount + argCount);
        int cursor = _entry.HasSelf ? 1 : 0;
        if (_entry.ReturnsValue)
            args[cursor++] = managedRet;

        for (int i = 0; i < argCount; i++)
        {
            Type expected = _hookParams[cursor + i].ParameterType;
            args[cursor + i] = Il2CppHookEngine.UnmarshalParamToManaged(rawArgs[i], slot.Parameters[i], expected, slot.Api);
        }

        object? updatedRet = InvokeUnderlying(args);
        return _entry.ReturnsValue
            ? Il2CppHookEngine.MarshalManagedToNative(updatedRet, slot.ReturnKind, slot.Api)
            : rawRet;
    }

    object?[] BuildPrefixSelf(HookSlot slot, IntPtr selfPtr, int extraSlots)
    {
        if (!_entry.HasSelf)
            return extraSlots == 0 ? Array.Empty<object?>() : new object?[extraSlots];

        var arr = new object?[1 + extraSlots];
        if (!slot.IsStatic)
        {
            Type expectedSelf = _hookParams.Length > 0 ? _hookParams[0].ParameterType : typeof(object);
            arr[0] = Il2CppObjectRegistry.Wrap(selfPtr, expectedSelf, slot.Api);
        }
        else if (_hookParams.Length > 0 && (_hookParams[0].ParameterType == typeof(object) || _hookParams[0].ParameterType == typeof(Type)))
        {
            arr[0] = slot.TargetClrType;
        }
        else
        {
            arr[0] = null;
        }
        return arr;
    }

    object? InvokeUnderlying(object?[] args)
    {
        try
        {
            return _method.Invoke(_singleton, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    bool InterpretBeforeResult(HookSlot slot, object? hookRet, out bool skip, out object? replacement)
    {
        skip = false;
        replacement = null;
        if (!_entry.ReturnsValue)
            return false;

        if (slot.ReturnKind == Il2CppAbiKind.Void)
        {
            if (hookRet is true)
            {
                skip = true;
                return true;
            }
            return false;
        }

        skip = true;
        replacement = hookRet;
        return true;
    }

    static (Argument[] Array, Dictionary<string, Argument> Dict) BuildDictionary(HookSlot slot, object?[] rawArgs, bool isBefore)
    {
        var arr = new Argument[slot.Parameters.Length];
        for (int i = 0; i < slot.Parameters.Length; i++)
        {
            var ps = slot.Parameters[i];
            Type? clrType = Il2CppHookEngine.ResolveClrType(ps.TypeName, ps.IsByRef ? ps.ElementKind : ps.AbiKind);
            object? val = (isBefore && ps.IsOut)
                ? null
                : Il2CppHookEngine.UnmarshalParamToManaged(rawArgs[i], ps, clrType, slot.Api);
            arr[i] = new Argument(string.IsNullOrEmpty(ps.Name) ? "arg" + i : ps.Name, val, clrType, ps.IsReadOnly);
        }
        return (arr, HookRuntime.ToDictionary(arr));
    }

    static void WriteBackDictionary(HookSlot slot, Argument[] arr, object?[] rawArgs, bool isBefore)
    {
        for (int i = 0; i < arr.Length; i++)
        {
            var ps = slot.Parameters[i];
            if (ps.IsReadOnly || (!isBefore && !ps.IsByRef))
                continue;
            if (!arr[i].IsModified)
                continue;
            WriteManagedParamBack(rawArgs, i, ps, arr[i].Value, slot.Api);
        }
    }

    static unsafe void WriteManagedParamBack(object?[] rawArgs, int index, ParamSpec ps, object? managedValue, Il2CppApi? api)
    {
        if (!ps.IsByRef)
        {
            rawArgs[index] = Il2CppHookEngine.MarshalManagedToNative(managedValue, ps.AbiKind, api);
            return;
        }

        IntPtr refPtr = rawArgs[index] is IntPtr p ? p : IntPtr.Zero;
        if (refPtr == IntPtr.Zero) return;

        object? nativeVal = Il2CppHookEngine.MarshalManagedToNative(managedValue, ps.ElementKind, api);
        WriteNativeValueToAddress(refPtr, ps.ElementKind, nativeVal);
    }

    static unsafe void WriteNativeValueToAddress(IntPtr addr, Il2CppAbiKind kind, object? nativeVal)
    {
        switch (kind)
        {
            case Il2CppAbiKind.Bool: *(byte*)addr = Convert.ToByte(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.I1: *(sbyte*)addr = Convert.ToSByte(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.U1: *(byte*)addr = Convert.ToByte(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.I2: *(short*)addr = Convert.ToInt16(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.U2: *(ushort*)addr = Convert.ToUInt16(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.Char: *(ushort*)addr = Convert.ToUInt16(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.I4: *(int*)addr = Convert.ToInt32(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.U4: *(uint*)addr = Convert.ToUInt32(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.I8: *(long*)addr = Convert.ToInt64(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.U8: *(ulong*)addr = Convert.ToUInt64(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.R4: *(float*)addr = Convert.ToSingle(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.R8: *(double*)addr = Convert.ToDouble(nativeVal, CultureInfo.InvariantCulture); break;
            case Il2CppAbiKind.UIntPtr: *(UIntPtr*)addr = nativeVal is UIntPtr u ? u : UIntPtr.Zero; break;
            default: *(IntPtr*)addr = nativeVal is IntPtr p ? p : IntPtr.Zero; break;
        }
    }

    static object? GetDefault(Type t) => t.IsValueType ? Activator.CreateInstance(t) : null;
}

internal static unsafe class Il2CppHookEngine
{
    static readonly ModuleBuilder DelegateModule = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("PaeIl2CppDelegates"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("PaeIl2CppDelegates");

    static readonly ConcurrentDictionary<string, Type> UnmanagedDelegateCache = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, Type?> ClrTypeCache = new(StringComparer.Ordinal);

    static readonly FieldInfo OrigPtrField = typeof(HookSlot).GetField(nameof(HookSlot.OrigPtr))!;
    static readonly FieldInfo ExpectedMethodInfoField = typeof(HookSlot).GetField(nameof(HookSlot.ExpectedMethodInfo))!;
    static readonly MethodInfo DispatchBeforeMethod = typeof(HookSlot).GetMethod(nameof(HookSlot.DispatchBefore))!;
    static readonly MethodInfo DispatchAfterMethod = typeof(HookSlot).GetMethod(nameof(HookSlot.DispatchAfter))!;
    static readonly MethodInfo EnterSlotGuardsMethod = typeof(HookSlot).GetMethod(nameof(HookSlot.EnterSlotGuards))!;
    static readonly MethodInfo ExitSlotGuardsMethod = typeof(HookSlot).GetMethod(nameof(HookSlot.ExitSlotGuards))!;
    static readonly FieldInfo IntPtrZeroField = typeof(IntPtr).GetField(nameof(IntPtr.Zero))!;

    public static HookSlot CreateSlot(
        HookEntry first,
        Il2CppApi? api,
        IntPtr expectedMethodInfo,
        List<HookEntry> entries,
        Func<HookEntry, (MethodInfo Method, object? Singleton)> hookResolver)
        => CreateSlot(
            first.Assembly, first.Namespace, first.TypeName, first.MethodName,
            first.IsFolded, first.IsStatic, first.ReturnKind, first.ReturnType,
            first.Parameters, api, expectedMethodInfo, entries, hookResolver, null, IntPtr.Zero);

    public static HookSlot CreateSlot(
        string assembly,
        string ns,
        string typeName,
        string methodName,
        bool isFolded,
        bool isStatic,
        Il2CppAbiKind returnKind,
        string returnType,
        List<ParamSpec> parameters,
        Il2CppApi? api,
        IntPtr expectedMethodInfo,
        IReadOnlyList<HookEntry> entries,
        Func<HookEntry, (MethodInfo Method, object? Singleton)> hookResolver,
        IReadOnlyList<StringSlotOverrideEntry>? slotOverrides,
        IntPtr libIl2CppBase)
    {
        Type? targetClrType = ResolveClrType(
            string.IsNullOrEmpty(ns) ? typeName : $"{ns}.{typeName}",
            Il2CppAbiKind.Object,
            assembly);
        Type managedReturnType = ResolveClrType(returnType, returnKind) ?? typeof(void);

        string display = string.IsNullOrEmpty(ns)
            ? $"{typeName}.{methodName}"
            : $"{ns}.{typeName}.{methodName}";

        var slot = new HookSlot(
            display,
            api,
            expectedMethodInfo,
            isFolded,
            isStatic,
            returnKind,
            managedReturnType,
            parameters.ToArray(),
            targetClrType);

        foreach (var entry in entries)
        {
            try
            {
                var (method, singleton) = hookResolver(entry);
                var bound = new BoundHook(entry, method, singleton);
                if (string.Equals(entry.Kind, "Before", StringComparison.OrdinalIgnoreCase))
                    slot.BeforeHooks.Add(bound);
                else
                    slot.AfterHooks.Add(bound);
            }
            catch (Exception ex)
            {
                string label = string.IsNullOrEmpty(entry.ModName) ? entry.HookAssembly : entry.ModName!;
                PaeAndroidLog.Error($"Failed to bind hook [{label}] for {display}: {ex}");
            }
        }

        if (slotOverrides != null)
        {
            foreach (var ov in slotOverrides)
            {
                IntPtr slotAddr = (IntPtr)((nint)libIl2CppBase + (nint)ov.SlotRva);
                IntPtr rooted = api != null ? api.NewRootedString(ov.ReplacementText) : IntPtr.Zero;
                slot.SlotGuards.Add(new StringSlotGuard(slotAddr, ov.ReplacementText, rooted));
            }
        }

        return slot;
    }

    public static Delegate BuildTrampolineDelegate(HookSlot slot)
    {
        Type nativeRet = AbiKindToNativeType(slot.ReturnKind);
        var nativeCallParams = new List<Type>();
        if (!slot.IsStatic)
            nativeCallParams.Add(typeof(IntPtr));
        foreach (var p in slot.Parameters)
            nativeCallParams.Add(AbiKindToNativeType(p.AbiKind));
        nativeCallParams.Add(typeof(IntPtr)); // trailing MethodInfo*

        Type[] callParamArray = nativeCallParams.ToArray();
        Type delegateType = GetOrCreateUnmanagedDelegateType(nativeRet, callParamArray);

        var dmParamTypes = new Type[1 + callParamArray.Length];
        dmParamTypes[0] = typeof(HookSlot);
        Array.Copy(callParamArray, 0, dmParamTypes, 1, callParamArray.Length);

        var dm = new DynamicMethod(
            $"PaeTrampoline_{Guid.NewGuid():N}",
            MethodAttributes.Public | MethodAttributes.Static,
            CallingConventions.Standard,
            nativeRet,
            dmParamTypes,
            typeof(HookSlot),
            skipVisibility: true);

        EmitTrampolineIl(dm.GetILGenerator(), slot, nativeRet, callParamArray);
        return dm.CreateDelegate(delegateType, slot);
    }

    static void EmitTrampolineIl(ILGenerator il, HookSlot slot, Type nativeRet, Type[] callParamArray)
    {
        int paramCount = slot.Parameters.Length;
        int paramStartArg = slot.IsStatic ? 1 : 2;
        int methodInfoArg = paramStartArg + paramCount;

        if (slot.IsFolded && slot.ExpectedMethodInfo != IntPtr.Zero)
        {
            Label proceed = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, ExpectedMethodInfoField);
            il.Emit(OpCodes.Ldarg, methodInfoArg);
            il.Emit(OpCodes.Beq, proceed);

            for (int i = 0; i < callParamArray.Length; i++)
                il.Emit(OpCodes.Ldarg, 1 + i);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, OrigPtrField);
            il.EmitCalli(OpCodes.Calli, CallingConvention.Cdecl, nativeRet, callParamArray);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(proceed);
        }

        var paramLocals = new LocalBuilder[paramCount];
        for (int i = 0; i < paramCount; i++)
        {
            Type pt = callParamArray[(slot.IsStatic ? 0 : 1) + i];
            paramLocals[i] = il.DeclareLocal(pt);
            il.Emit(OpCodes.Ldarg, paramStartArg + i);
            il.Emit(OpCodes.Stloc, paramLocals[i]);
        }

        var rawArgsLoc = il.DeclareLocal(typeof(object[]));
        il.Emit(OpCodes.Ldc_I4, paramCount);
        il.Emit(OpCodes.Newarr, typeof(object));
        il.Emit(OpCodes.Stloc, rawArgsLoc);
        for (int i = 0; i < paramCount; i++)
        {
            il.Emit(OpCodes.Ldloc, rawArgsLoc);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldloc, paramLocals[i]);
            if (paramLocals[i].LocalType.IsValueType)
                il.Emit(OpCodes.Box, paramLocals[i].LocalType);
            il.Emit(OpCodes.Stelem_Ref);
        }

        if (slot.HasBeforeHooks)
        {
            var skipLoc = il.DeclareLocal(typeof(bool));
            var replLoc = il.DeclareLocal(typeof(object));
            var runOrigLabel = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            EmitLoadSelfPtr(il, slot);
            il.Emit(OpCodes.Ldloc, rawArgsLoc);
            il.Emit(OpCodes.Ldloca, skipLoc);
            il.Emit(OpCodes.Ldloca, replLoc);
            il.Emit(OpCodes.Call, DispatchBeforeMethod);

            il.Emit(OpCodes.Ldloc, skipLoc);
            il.Emit(OpCodes.Brfalse, runOrigLabel);

            if (nativeRet != typeof(void))
            {
                il.Emit(OpCodes.Ldloc, replLoc);
                il.Emit(OpCodes.Unbox_Any, nativeRet);
            }
            il.Emit(OpCodes.Ret);

            il.MarkLabel(runOrigLabel);
            for (int i = 0; i < paramCount; i++)
            {
                il.Emit(OpCodes.Ldloc, rawArgsLoc);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                il.Emit(OpCodes.Unbox_Any, paramLocals[i].LocalType);
                il.Emit(OpCodes.Stloc, paramLocals[i]);
            }
        }

        LocalBuilder? retLoc = nativeRet == typeof(void) ? null : il.DeclareLocal(nativeRet);

        if (slot.HasSlotGuards)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, EnterSlotGuardsMethod);
            il.BeginExceptionBlock();
        }

        if (!slot.IsStatic)
            il.Emit(OpCodes.Ldarg_1);
        for (int i = 0; i < paramCount; i++)
            il.Emit(OpCodes.Ldloc, paramLocals[i]);
        il.Emit(OpCodes.Ldarg, methodInfoArg);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, OrigPtrField);
        il.EmitCalli(OpCodes.Calli, CallingConvention.Cdecl, nativeRet, callParamArray);

        if (retLoc != null)
            il.Emit(OpCodes.Stloc, retLoc);

        if (slot.HasSlotGuards)
        {
            il.BeginFinallyBlock();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ExitSlotGuardsMethod);
            il.EndExceptionBlock();
        }

        if (slot.HasAfterHooks)
        {
            var rawRetLoc = il.DeclareLocal(typeof(object));
            if (retLoc != null)
            {
                il.Emit(OpCodes.Ldloc, retLoc);
                if (nativeRet.IsValueType)
                    il.Emit(OpCodes.Box, nativeRet);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }
            il.Emit(OpCodes.Stloc, rawRetLoc);

            il.Emit(OpCodes.Ldarg_0);
            EmitLoadSelfPtr(il, slot);
            il.Emit(OpCodes.Ldloc, rawArgsLoc);
            il.Emit(OpCodes.Ldloca, rawRetLoc);
            il.Emit(OpCodes.Call, DispatchAfterMethod);

            if (retLoc != null)
            {
                il.Emit(OpCodes.Ldloc, rawRetLoc);
                il.Emit(OpCodes.Unbox_Any, nativeRet);
                il.Emit(OpCodes.Stloc, retLoc);
            }
        }

        if (retLoc != null)
            il.Emit(OpCodes.Ldloc, retLoc);
        il.Emit(OpCodes.Ret);
    }

    static void EmitLoadSelfPtr(ILGenerator il, HookSlot slot)
    {
        if (!slot.IsStatic)
            il.Emit(OpCodes.Ldarg_1);
        else
            il.Emit(OpCodes.Ldsfld, IntPtrZeroField);
    }

    internal static Type AbiKindToNativeType(Il2CppAbiKind kind) => kind switch
    {
        Il2CppAbiKind.Void => typeof(void),
        Il2CppAbiKind.Bool => typeof(byte),
        Il2CppAbiKind.I1 => typeof(sbyte),
        Il2CppAbiKind.U1 => typeof(byte),
        Il2CppAbiKind.I2 => typeof(short),
        Il2CppAbiKind.U2 => typeof(ushort),
        Il2CppAbiKind.Char => typeof(ushort),
        Il2CppAbiKind.I4 => typeof(int),
        Il2CppAbiKind.U4 => typeof(uint),
        Il2CppAbiKind.I8 => typeof(long),
        Il2CppAbiKind.U8 => typeof(ulong),
        Il2CppAbiKind.R4 => typeof(float),
        Il2CppAbiKind.R8 => typeof(double),
        Il2CppAbiKind.UIntPtr => typeof(UIntPtr),
        _ => typeof(IntPtr),
    };

    static Type GetOrCreateUnmanagedDelegateType(Type returnType, Type[] parameterTypes)
    {
        string key = returnType.FullName + "(" + string.Join(",", parameterTypes.Select(t => t.FullName)) + ")";
        return UnmanagedDelegateCache.GetOrAdd(key, _ =>
        {
            var tb = DelegateModule.DefineType(
                $"PaeCdeclDelegate_{Guid.NewGuid():N}",
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.AutoClass | TypeAttributes.AnsiClass,
                typeof(MulticastDelegate));

            var ctorAttr = typeof(UnmanagedFunctionPointerAttribute).GetConstructor(new[] { typeof(CallingConvention) })!;
            tb.SetCustomAttribute(new CustomAttributeBuilder(ctorAttr, new object[] { CallingConvention.Cdecl }));

            var ctor = tb.DefineConstructor(
                MethodAttributes.RTSpecialName | MethodAttributes.HideBySig | MethodAttributes.Public,
                CallingConventions.Standard,
                new[] { typeof(object), typeof(IntPtr) });
            ctor.SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);

            var invoke = tb.DefineMethod(
                "Invoke",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
                CallingConventions.Standard,
                returnType,
                parameterTypes);
            invoke.SetImplementationFlags(MethodImplAttributes.Runtime | MethodImplAttributes.Managed);

            return tb.CreateType()!;
        });
    }

    internal static Type? ResolveClrType(string fullName, Il2CppAbiKind fallbackKind, string? assemblyHint = null)
    {
        if (string.IsNullOrEmpty(fullName))
            return FallbackClrType(fallbackKind);

        string clean = fullName.Replace('/', '+');
        if (clean.EndsWith("&", StringComparison.Ordinal))
            clean = clean[..^1];

        string cacheKey = (assemblyHint ?? "") + "|" + clean;
        return ClrTypeCache.GetOrAdd(cacheKey, _ =>
        {
            if (Type.GetType(clean, throwOnError: false) is { } corlibType)
                return corlibType;

            if (!string.IsNullOrEmpty(assemblyHint))
            {
                string stem = Path.GetFileNameWithoutExtension(assemblyHint);
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(asm.GetName().Name, stem, StringComparison.OrdinalIgnoreCase)) continue;
                    if (asm.GetType(clean, throwOnError: false) is { } hinted)
                        return hinted;
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                if (asm.GetType(clean, throwOnError: false) is { } found)
                    return found;
            }
            return FallbackClrType(fallbackKind);
        });
    }

    static Type FallbackClrType(Il2CppAbiKind kind) => kind switch
    {
        Il2CppAbiKind.Void => typeof(void),
        Il2CppAbiKind.Bool => typeof(bool),
        Il2CppAbiKind.I1 => typeof(sbyte),
        Il2CppAbiKind.U1 => typeof(byte),
        Il2CppAbiKind.I2 => typeof(short),
        Il2CppAbiKind.U2 => typeof(ushort),
        Il2CppAbiKind.Char => typeof(char),
        Il2CppAbiKind.I4 => typeof(int),
        Il2CppAbiKind.U4 => typeof(uint),
        Il2CppAbiKind.I8 => typeof(long),
        Il2CppAbiKind.U8 => typeof(ulong),
        Il2CppAbiKind.R4 => typeof(float),
        Il2CppAbiKind.R8 => typeof(double),
        Il2CppAbiKind.IntPtr => typeof(IntPtr),
        Il2CppAbiKind.UIntPtr => typeof(UIntPtr),
        Il2CppAbiKind.String => typeof(string),
        _ => typeof(object),
    };

    internal static object? UnmarshalParamToManaged(object? rawArg, ParamSpec spec, Type? expectedType, Il2CppApi? api)
    {
        if (!spec.IsByRef)
            return UnmarshalNativeToManaged(rawArg, spec.AbiKind, expectedType, api);

        IntPtr refPtr = rawArg is IntPtr p ? p : IntPtr.Zero;
        if (refPtr == IntPtr.Zero) return null;
        object? deref = ReadNativeValueFromAddress(refPtr, spec.ElementKind);
        return UnmarshalNativeToManaged(deref, spec.ElementKind, expectedType, api);
    }

    static unsafe object? ReadNativeValueFromAddress(IntPtr addr, Il2CppAbiKind kind)
    {
        switch (kind)
        {
            case Il2CppAbiKind.Bool: return *(byte*)addr;
            case Il2CppAbiKind.I1: return *(sbyte*)addr;
            case Il2CppAbiKind.U1: return *(byte*)addr;
            case Il2CppAbiKind.I2: return *(short*)addr;
            case Il2CppAbiKind.U2: return *(ushort*)addr;
            case Il2CppAbiKind.Char: return *(ushort*)addr;
            case Il2CppAbiKind.I4: return *(int*)addr;
            case Il2CppAbiKind.U4: return *(uint*)addr;
            case Il2CppAbiKind.I8: return *(long*)addr;
            case Il2CppAbiKind.U8: return *(ulong*)addr;
            case Il2CppAbiKind.R4: return *(float*)addr;
            case Il2CppAbiKind.R8: return *(double*)addr;
            case Il2CppAbiKind.UIntPtr: return *(UIntPtr*)addr;
            default: return *(IntPtr*)addr;
        }
    }

    internal static object? UnmarshalNativeToManaged(object? raw, Il2CppAbiKind kind, Type? expectedType, Il2CppApi? api)
    {
        switch (kind)
        {
            case Il2CppAbiKind.Void:
                return null;
            case Il2CppAbiKind.Bool:
                return Convert.ToByte(raw, CultureInfo.InvariantCulture) != 0;
            case Il2CppAbiKind.Char:
                return (char)Convert.ToUInt16(raw, CultureInfo.InvariantCulture);
            case Il2CppAbiKind.String:
                return api == null ? null : api.ReadString(raw is IntPtr sp ? sp : IntPtr.Zero);
            case Il2CppAbiKind.Object:
                return api == null ? raw : Il2CppObjectRegistry.Wrap(raw is IntPtr op ? op : IntPtr.Zero, expectedType, api);
            case Il2CppAbiKind.IntPtr:
            case Il2CppAbiKind.UIntPtr:
                return raw;
            default:
                if (expectedType != null && expectedType.IsEnum && raw != null)
                    return Enum.ToObject(expectedType, raw);
                return raw;
        }
    }

    internal static object MarshalManagedToNative(object? managed, Il2CppAbiKind kind, Il2CppApi? api)
    {
        var c = CultureInfo.InvariantCulture;
        switch (kind)
        {
            case Il2CppAbiKind.Bool:
                return Convert.ToBoolean(managed, c) ? (byte)1 : (byte)0;
            case Il2CppAbiKind.I1:
                return Convert.ToSByte(managed, c);
            case Il2CppAbiKind.U1:
                return Convert.ToByte(managed, c);
            case Il2CppAbiKind.I2:
                return Convert.ToInt16(managed, c);
            case Il2CppAbiKind.U2:
                return Convert.ToUInt16(managed, c);
            case Il2CppAbiKind.Char:
                return (ushort)Convert.ToChar(managed, c);
            case Il2CppAbiKind.I4:
                return managed is Enum e4 ? Convert.ToInt32(e4, c) : Convert.ToInt32(managed, c);
            case Il2CppAbiKind.U4:
                return managed is Enum eu4 ? Convert.ToUInt32(eu4, c) : Convert.ToUInt32(managed, c);
            case Il2CppAbiKind.I8:
                return managed is Enum e8 ? Convert.ToInt64(e8, c) : Convert.ToInt64(managed, c);
            case Il2CppAbiKind.U8:
                return managed is Enum eu8 ? Convert.ToUInt64(eu8, c) : Convert.ToUInt64(managed, c);
            case Il2CppAbiKind.R4:
                return Convert.ToSingle(managed, c);
            case Il2CppAbiKind.R8:
                return Convert.ToDouble(managed, c);
            case Il2CppAbiKind.IntPtr:
                return managed is IntPtr p ? p : IntPtr.Zero;
            case Il2CppAbiKind.UIntPtr:
                return managed is UIntPtr u ? u : UIntPtr.Zero;
            case Il2CppAbiKind.String:
                return managed == null || api == null ? IntPtr.Zero : api.NewString(Convert.ToString(managed, c));
            case Il2CppAbiKind.Object:
            case Il2CppAbiKind.ByRef:
                return Il2CppObjectRegistry.Unwrap(managed);
            default:
                return IntPtr.Zero;
        }
    }
}
