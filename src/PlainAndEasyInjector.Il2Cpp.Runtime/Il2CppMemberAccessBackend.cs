using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

internal sealed unsafe class Il2CppMemberAccessBackend : IMemberAccessBackend
{
    const uint MethodAttrStatic = 0x0010;
    const uint MethodAttrVirtual = 0x0040;

    readonly Il2CppApi _api;

    public Il2CppMemberAccessBackend(Il2CppApi api)
    {
        _api = api;
    }

    public bool TryGetMember(object target, string name, out object? value)
    {
        if (target is Type staticType)
            return TryGetStatic(staticType, name, out value);

        if (!Il2CppObjectRegistry.TryGetNativeRef(target, out var nativeRef))
        {
            value = null;
            return false;
        }

        _api.EnsureThreadAttached();
        IntPtr field = FindFieldInHierarchy(nativeRef.ClassPtr, name);
        if (field != IntPtr.Zero)
        {
            bool isStatic = _api.FieldIsStatic(field);
            value = ReadFieldValue(isStatic ? IntPtr.Zero : nativeRef.Pointer, field, isStatic);
            return true;
        }

        IntPtr getter = FindMethodInHierarchy(nativeRef.ClassPtr, "get_" + name, 0);
        if (getter != IntPtr.Zero)
        {
            bool isStatic = (_api.MethodGetFlags(getter) & MethodAttrStatic) != 0;
            value = InvokeMethodCore(getter, isStatic ? IntPtr.Zero : nativeRef.Pointer, Array.Empty<object?>(), isStatic);
            return true;
        }

        throw new MissingMemberException(target.GetType().FullName, name);
    }

    public bool TrySetMember(object target, string name, object? value)
    {
        if (target is Type staticType)
            return TrySetStatic(staticType, name, value);

        if (!Il2CppObjectRegistry.TryGetNativeRef(target, out var nativeRef))
            return false;

        _api.EnsureThreadAttached();
        IntPtr field = FindFieldInHierarchy(nativeRef.ClassPtr, name);
        if (field != IntPtr.Zero)
        {
            bool isStatic = _api.FieldIsStatic(field);
            WriteFieldValue(isStatic ? IntPtr.Zero : nativeRef.Pointer, field, isStatic, value);
            return true;
        }

        IntPtr setter = FindMethodInHierarchy(nativeRef.ClassPtr, "set_" + name, 1);
        if (setter != IntPtr.Zero)
        {
            bool isStatic = (_api.MethodGetFlags(setter) & MethodAttrStatic) != 0;
            InvokeMethodCore(setter, isStatic ? IntPtr.Zero : nativeRef.Pointer, new[] { value }, isStatic);
            return true;
        }

        IntPtr backing = FindFieldInHierarchy(nativeRef.ClassPtr, $"<{name}>k__BackingField");
        if (backing != IntPtr.Zero)
        {
            bool isStatic = _api.FieldIsStatic(backing);
            WriteFieldValue(isStatic ? IntPtr.Zero : nativeRef.Pointer, backing, isStatic, value);
            return true;
        }

        throw new MissingMemberException(target.GetType().FullName, name);
    }

    public bool TryGetStatic(Type type, string name, out object? value)
    {
        IntPtr klass = Il2CppObjectRegistry.ResolveIl2CppClass(type, _api);
        if (klass == IntPtr.Zero)
        {
            value = null;
            return false;
        }

        _api.EnsureThreadAttached();
        IntPtr field = FindFieldInHierarchy(klass, name);
        if (field != IntPtr.Zero && _api.FieldIsStatic(field))
        {
            value = ReadFieldValue(IntPtr.Zero, field, isStatic: true);
            return true;
        }

        IntPtr getter = FindMethodInHierarchy(klass, "get_" + name, 0);
        if (getter != IntPtr.Zero && (_api.MethodGetFlags(getter) & MethodAttrStatic) != 0)
        {
            value = InvokeMethodCore(getter, IntPtr.Zero, Array.Empty<object?>(), isStatic: true);
            return true;
        }

        throw new MissingMemberException(type.FullName, name);
    }

    public bool TrySetStatic(Type type, string name, object? value)
    {
        IntPtr klass = Il2CppObjectRegistry.ResolveIl2CppClass(type, _api);
        if (klass == IntPtr.Zero)
            return false;

        _api.EnsureThreadAttached();
        IntPtr field = FindFieldInHierarchy(klass, name);
        if (field != IntPtr.Zero && _api.FieldIsStatic(field))
        {
            WriteFieldValue(IntPtr.Zero, field, isStatic: true, value);
            return true;
        }

        IntPtr setter = FindMethodInHierarchy(klass, "set_" + name, 1);
        if (setter != IntPtr.Zero && (_api.MethodGetFlags(setter) & MethodAttrStatic) != 0)
        {
            InvokeMethodCore(setter, IntPtr.Zero, new[] { value }, isStatic: true);
            return true;
        }

        IntPtr backing = FindFieldInHierarchy(klass, $"<{name}>k__BackingField");
        if (backing != IntPtr.Zero && _api.FieldIsStatic(backing))
        {
            WriteFieldValue(IntPtr.Zero, backing, isStatic: true, value);
            return true;
        }

        throw new MissingMemberException(type.FullName, name);
    }

    public bool TryCallMethod(object target, string name, object?[] args, out object? result)
    {
        IntPtr objPtr = IntPtr.Zero;
        IntPtr klass;
        bool forceStatic;

        if (target is Type staticType)
        {
            klass = Il2CppObjectRegistry.ResolveIl2CppClass(staticType, _api);
            if (klass == IntPtr.Zero)
            {
                result = null;
                return false;
            }
            forceStatic = true;
        }
        else
        {
            if (!Il2CppObjectRegistry.TryGetNativeRef(target, out var nativeRef))
            {
                result = null;
                return false;
            }
            objPtr = nativeRef.Pointer;
            klass = nativeRef.ClassPtr;
            forceStatic = false;
        }

        _api.EnsureThreadAttached();
        IntPtr method = FindMethodInHierarchy(klass, name, args.Length, forceStatic);
        if (method == IntPtr.Zero)
            throw new MissingMethodException(_api.ClassGetName(klass) ?? target.ToString(), name);

        bool isStatic = (_api.MethodGetFlags(method) & MethodAttrStatic) != 0;
        result = InvokeMethodCore(method, isStatic ? IntPtr.Zero : objPtr, args, isStatic);
        return true;
    }

    IntPtr FindFieldInHierarchy(IntPtr klass, string name)
    {
        for (IntPtr cur = klass; cur != IntPtr.Zero; cur = _api.ClassGetParent(cur))
        {
            IntPtr f = _api.ClassGetFieldFromName(cur, name);
            if (f != IntPtr.Zero)
                return f;
        }
        return IntPtr.Zero;
    }

    IntPtr FindMethodInHierarchy(IntPtr klass, string name, int paramCount, bool requireStatic = false)
    {
        for (IntPtr cur = klass; cur != IntPtr.Zero; cur = _api.ClassGetParent(cur))
        {
            IntPtr iter = IntPtr.Zero;
            IntPtr m;
            while ((m = _api.ClassGetMethods(cur, ref iter)) != IntPtr.Zero)
            {
                if (!string.Equals(_api.MethodGetName(m), name, StringComparison.Ordinal))
                    continue;
                if (_api.MethodGetParamCount(m) != (uint)paramCount)
                    continue;
                if (requireStatic && (_api.MethodGetFlags(m) & MethodAttrStatic) == 0)
                    continue;
                return m;
            }
        }
        return IntPtr.Zero;
    }

    Il2CppTypeEnum EffectiveKind(IntPtr il2cppType)
    {
        var kind = _api.TypeGetKind(il2cppType);
        if (kind == Il2CppTypeEnum.ValueType)
        {
            IntPtr klass = _api.TypeGetClassOrElementClass(il2cppType);
            if (_api.ClassIsEnum(klass))
            {
                IntPtr elemKlass = _api.ClassGetElementClass(klass);
                if (elemKlass != IntPtr.Zero)
                {
                    IntPtr underlyingField = _api.ClassGetFieldFromName(klass, "value__");
                    if (underlyingField != IntPtr.Zero)
                        return _api.TypeGetKind(_api.FieldGetType(underlyingField));
                }
                return Il2CppTypeEnum.I4;
            }
        }
        return kind;
    }

    object? ReadFieldValue(IntPtr objPtr, IntPtr field, bool isStatic)
    {
        IntPtr ftype = _api.FieldGetType(field);
        var kind = EffectiveKind(ftype);
        ulong buf = 0;
        void* pBuf = &buf;

        if (isStatic) _api.FieldStaticGetValue(field, pBuf);
        else _api.FieldGetValue(objPtr, field, pBuf);

        return UnmarshalValueFromBuffer(kind, pBuf);
    }

    void WriteFieldValue(IntPtr objPtr, IntPtr field, bool isStatic, object? value)
    {
        IntPtr ftype = _api.FieldGetType(field);
        var kind = EffectiveKind(ftype);

        if (IsReferenceKind(kind))
        {
            IntPtr refPtr = MarshalToIl2CppObjectPtr(kind, value);
            if (isStatic) _api.FieldStaticSetValue(field, (void*)refPtr);
            else _api.FieldSetValueObject(objPtr, field, refPtr);
            return;
        }

        ulong buf = 0;
        WritePrimitiveToBuffer(kind, value, &buf);
        if (isStatic) _api.FieldStaticSetValue(field, &buf);
        else _api.FieldSetValue(objPtr, field, &buf);
    }

    object? InvokeMethodCore(IntPtr method, IntPtr objPtr, object?[] args, bool isStatic)
    {
        if (!isStatic && objPtr != IntPtr.Zero && (_api.MethodGetFlags(method) & MethodAttrVirtual) != 0)
            method = _api.ObjectGetVirtualMethod(objPtr, method);

        uint count = _api.MethodGetParamCount(method);
        if (args.Length != (int)count)
            throw new InvalidOperationException($"Method argument count mismatch: expected {count}, got {args.Length}.");

        IntPtr* rawPtrs = stackalloc IntPtr[(int)Math.Max(1u, count)];
        ulong* primStorage = stackalloc ulong[(int)Math.Max(1u, count)];
        void** argPtrs = count == 0 ? null : (void**)rawPtrs;

        for (int i = 0; i < (int)count; i++)
        {
            IntPtr ptype = _api.MethodGetParam(method, (uint)i);
            var kind = EffectiveKind(ptype);
            if (IsReferenceKind(kind))
            {
                argPtrs[i] = (void*)MarshalToIl2CppObjectPtr(kind, args[i]);
            }
            else
            {
                WritePrimitiveToBuffer(kind, args[i], &primStorage[i]);
                argPtrs[i] = &primStorage[i];
            }
        }

        IntPtr retObj = _api.RuntimeInvoke(method, isStatic ? IntPtr.Zero : objPtr, argPtrs, out IntPtr exc);
        if (exc != IntPtr.Zero)
        {
            string? msg = TryReadExceptionMessage(exc);
            throw new InvalidOperationException($"IL2CPP call threw exception: {msg ?? $"0x{exc:X}"}");
        }

        IntPtr retType = _api.MethodGetReturnType(method);
        var retKind = EffectiveKind(retType);
        if (retKind == Il2CppTypeEnum.Void || retObj == IntPtr.Zero)
            return null;

        if (retKind == Il2CppTypeEnum.String)
            return _api.ReadString(retObj);

        if (IsReferenceKind(retKind))
            return Il2CppObjectRegistry.Wrap(retObj, null, _api);

        void* unboxed = _api.ObjectUnbox(retObj);
        return unboxed == null ? null : UnmarshalValueFromBuffer(retKind, unboxed);
    }

    string? TryReadExceptionMessage(IntPtr exc)
    {
        try
        {
            IntPtr klass = _api.ObjectGetClass(exc);
            IntPtr msgField = FindFieldInHierarchy(klass, "_message");
            if (msgField == IntPtr.Zero)
                msgField = FindFieldInHierarchy(klass, "m_Message");
            if (msgField == IntPtr.Zero) return null;
            IntPtr msgPtr = IntPtr.Zero;
            _api.FieldGetValue(exc, msgField, &msgPtr);
            return _api.ReadString(msgPtr);
        }
        catch
        {
            return null;
        }
    }

    object? UnmarshalValueFromBuffer(Il2CppTypeEnum kind, void* buf)
    {
        switch (kind)
        {
            case Il2CppTypeEnum.Boolean: return *(byte*)buf != 0;
            case Il2CppTypeEnum.Char: return (char)*(ushort*)buf;
            case Il2CppTypeEnum.I1: return *(sbyte*)buf;
            case Il2CppTypeEnum.U1: return *(byte*)buf;
            case Il2CppTypeEnum.I2: return *(short*)buf;
            case Il2CppTypeEnum.U2: return *(ushort*)buf;
            case Il2CppTypeEnum.I4: return *(int*)buf;
            case Il2CppTypeEnum.U4: return *(uint*)buf;
            case Il2CppTypeEnum.I8: return *(long*)buf;
            case Il2CppTypeEnum.U8: return *(ulong*)buf;
            case Il2CppTypeEnum.R4: return *(float*)buf;
            case Il2CppTypeEnum.R8: return *(double*)buf;
            case Il2CppTypeEnum.I:
            case Il2CppTypeEnum.Ptr:
            case Il2CppTypeEnum.FnPtr:
                return *(IntPtr*)buf;
            case Il2CppTypeEnum.U: return *(UIntPtr*)buf;
            case Il2CppTypeEnum.String: return _api.ReadString(*(IntPtr*)buf);
            case Il2CppTypeEnum.Class:
            case Il2CppTypeEnum.Object:
            case Il2CppTypeEnum.GenericInst:
            case Il2CppTypeEnum.SzArray:
            case Il2CppTypeEnum.Array:
                return Il2CppObjectRegistry.Wrap(*(IntPtr*)buf, null, _api);
            default:
                throw new NotSupportedException($"Unsupported IL2CPP member type kind: {kind}");
        }
    }

    static bool IsReferenceKind(Il2CppTypeEnum kind) => kind is
        Il2CppTypeEnum.String or
        Il2CppTypeEnum.Class or
        Il2CppTypeEnum.Object or
        Il2CppTypeEnum.GenericInst or
        Il2CppTypeEnum.SzArray or
        Il2CppTypeEnum.Array;

    IntPtr MarshalToIl2CppObjectPtr(Il2CppTypeEnum kind, object? value)
    {
        if (value == null) return IntPtr.Zero;
        if (kind == Il2CppTypeEnum.String || value is string)
            return _api.NewString(Convert.ToString(value, CultureInfo.InvariantCulture));
        return Il2CppObjectRegistry.Unwrap(value);
    }

    static void WritePrimitiveToBuffer(Il2CppTypeEnum kind, object? value, void* buf)
    {
        var c = CultureInfo.InvariantCulture;
        switch (kind)
        {
            case Il2CppTypeEnum.Boolean: *(byte*)buf = Convert.ToBoolean(value, c) ? (byte)1 : (byte)0; break;
            case Il2CppTypeEnum.Char: *(ushort*)buf = Convert.ToChar(value, c); break;
            case Il2CppTypeEnum.I1: *(sbyte*)buf = Convert.ToSByte(value, c); break;
            case Il2CppTypeEnum.U1: *(byte*)buf = Convert.ToByte(value, c); break;
            case Il2CppTypeEnum.I2: *(short*)buf = Convert.ToInt16(value, c); break;
            case Il2CppTypeEnum.U2: *(ushort*)buf = Convert.ToUInt16(value, c); break;
            case Il2CppTypeEnum.I4: *(int*)buf = Convert.ToInt32(value, c); break;
            case Il2CppTypeEnum.U4: *(uint*)buf = Convert.ToUInt32(value, c); break;
            case Il2CppTypeEnum.I8: *(long*)buf = Convert.ToInt64(value, c); break;
            case Il2CppTypeEnum.U8: *(ulong*)buf = Convert.ToUInt64(value, c); break;
            case Il2CppTypeEnum.R4: *(float*)buf = Convert.ToSingle(value, c); break;
            case Il2CppTypeEnum.R8: *(double*)buf = Convert.ToDouble(value, c); break;
            case Il2CppTypeEnum.I: *(IntPtr*)buf = value is IntPtr p ? p : (IntPtr)Convert.ToInt64(value, c); break;
            case Il2CppTypeEnum.U: *(UIntPtr*)buf = value is UIntPtr u ? u : (UIntPtr)Convert.ToUInt64(value, c); break;
            default: throw new NotSupportedException($"Unsupported IL2CPP primitive write kind: {kind}");
        }
    }
}
