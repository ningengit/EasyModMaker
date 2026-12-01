using System.Runtime.InteropServices;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

internal enum Il2CppTypeEnum : byte
{
    Void = 0x01,
    Boolean = 0x02,
    Char = 0x03,
    I1 = 0x04,
    U1 = 0x05,
    I2 = 0x06,
    U2 = 0x07,
    I4 = 0x08,
    U4 = 0x09,
    I8 = 0x0a,
    U8 = 0x0b,
    R4 = 0x0c,
    R8 = 0x0d,
    String = 0x0e,
    Ptr = 0x0f,
    ByRef = 0x10,
    ValueType = 0x11,
    Class = 0x12,
    Var = 0x13,
    Array = 0x14,
    GenericInst = 0x15,
    I = 0x18,
    U = 0x19,
    FnPtr = 0x1b,
    Object = 0x1c,
    SzArray = 0x1d,
    MVar = 0x1e,
    Enum = 0x55,
}

internal sealed unsafe class Il2CppApi
{
    const int FieldAttrStatic = 0x0010;

    readonly delegate* unmanaged[Cdecl]<IntPtr> _domainGet;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _threadAttach;
    readonly delegate* unmanaged[Cdecl]<IntPtr, nuint*, IntPtr*> _domainGetAssemblies;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _assemblyGetImage;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*> _imageGetName;

    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, IntPtr> _classFromName;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _classGetParent;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, IntPtr> _classGetNestedTypes;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*> _classGetName;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*> _classGetNamespace;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, IntPtr> _classGetMethods;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, IntPtr> _classGetFieldFromName;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr> _classGetMethodFromName;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte> _classIsValueType;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte> _classIsEnum;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _classGetElementClass;

    readonly delegate* unmanaged[Cdecl]<IntPtr, byte*> _methodGetName;
    readonly delegate* unmanaged[Cdecl]<IntPtr, uint> _methodGetParamCount;
    readonly delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr> _methodGetParam;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _methodGetReturnType;
    readonly delegate* unmanaged[Cdecl]<IntPtr, uint> _methodGetToken;
    readonly delegate* unmanaged[Cdecl]<IntPtr, uint*, uint> _methodGetFlags;

    readonly delegate* unmanaged[Cdecl]<IntPtr, int> _fieldGetFlags;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _fieldGetType;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void*, void> _fieldGetValue;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void*, void> _fieldSetValue;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void> _fieldSetValueObject;
    readonly delegate* unmanaged[Cdecl]<IntPtr, void*, void> _fieldStaticGetValue;
    readonly delegate* unmanaged[Cdecl]<IntPtr, void*, void> _fieldStaticSetValue;

    readonly delegate* unmanaged[Cdecl]<IntPtr, int> _typeGetType;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _typeGetClassOrElementClass;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr> _objectGetClass;
    readonly delegate* unmanaged[Cdecl]<IntPtr, void*> _objectUnbox;
    readonly delegate* unmanaged[Cdecl]<IntPtr, void*, IntPtr> _valueBox;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr> _objectGetVirtualMethod;
    readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void**, IntPtr*, IntPtr> _runtimeInvoke;

    readonly delegate* unmanaged[Cdecl]<IntPtr, int> _stringLength;
    readonly delegate* unmanaged[Cdecl]<IntPtr, char*> _stringChars;
    readonly delegate* unmanaged[Cdecl]<char*, int, IntPtr> _stringNewUtf16;
    readonly delegate* unmanaged[Cdecl]<IntPtr, byte, uint> _gcHandleNew;

    public Il2CppApi(IntPtr libIl2CppHandle)
    {
        _domainGet = (delegate* unmanaged[Cdecl]<IntPtr>)Get(libIl2CppHandle, "il2cpp_domain_get");
        _threadAttach = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetOptional(libIl2CppHandle, "il2cpp_thread_attach");
        _domainGetAssemblies = (delegate* unmanaged[Cdecl]<IntPtr, nuint*, IntPtr*>)Get(libIl2CppHandle, "il2cpp_domain_get_assemblies");
        _assemblyGetImage = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_assembly_get_image");
        _imageGetName = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)Get(libIl2CppHandle, "il2cpp_image_get_name");

        _classFromName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, byte*, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_from_name");
        _classGetParent = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_get_parent");
        _classGetNestedTypes = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_get_nested_types");
        _classGetName = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)Get(libIl2CppHandle, "il2cpp_class_get_name");
        _classGetNamespace = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)Get(libIl2CppHandle, "il2cpp_class_get_namespace");
        _classGetMethods = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr*, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_get_methods");
        _classGetFieldFromName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_get_field_from_name");
        _classGetMethodFromName = (delegate* unmanaged[Cdecl]<IntPtr, byte*, int, IntPtr>)Get(libIl2CppHandle, "il2cpp_class_get_method_from_name");
        _classIsValueType = (delegate* unmanaged[Cdecl]<IntPtr, byte>)GetOptional(libIl2CppHandle, "il2cpp_class_is_valuetype");
        _classIsEnum = (delegate* unmanaged[Cdecl]<IntPtr, byte>)GetOptional(libIl2CppHandle, "il2cpp_class_is_enum");
        _classGetElementClass = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)GetOptional(libIl2CppHandle, "il2cpp_class_get_element_class");

        _methodGetName = (delegate* unmanaged[Cdecl]<IntPtr, byte*>)Get(libIl2CppHandle, "il2cpp_method_get_name");
        _methodGetParamCount = (delegate* unmanaged[Cdecl]<IntPtr, uint>)Get(libIl2CppHandle, "il2cpp_method_get_param_count");
        _methodGetParam = (delegate* unmanaged[Cdecl]<IntPtr, uint, IntPtr>)Get(libIl2CppHandle, "il2cpp_method_get_param");
        _methodGetReturnType = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_method_get_return_type");
        _methodGetToken = (delegate* unmanaged[Cdecl]<IntPtr, uint>)Get(libIl2CppHandle, "il2cpp_method_get_token");
        _methodGetFlags = (delegate* unmanaged[Cdecl]<IntPtr, uint*, uint>)Get(libIl2CppHandle, "il2cpp_method_get_flags");

        _fieldGetFlags = (delegate* unmanaged[Cdecl]<IntPtr, int>)Get(libIl2CppHandle, "il2cpp_field_get_flags");
        _fieldGetType = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_field_get_type");
        _fieldGetValue = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void*, void>)Get(libIl2CppHandle, "il2cpp_field_get_value");
        _fieldSetValue = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void*, void>)Get(libIl2CppHandle, "il2cpp_field_set_value");
        _fieldSetValueObject = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)GetOptional(libIl2CppHandle, "il2cpp_field_set_value_object");
        _fieldStaticGetValue = (delegate* unmanaged[Cdecl]<IntPtr, void*, void>)Get(libIl2CppHandle, "il2cpp_field_static_get_value");
        _fieldStaticSetValue = (delegate* unmanaged[Cdecl]<IntPtr, void*, void>)Get(libIl2CppHandle, "il2cpp_field_static_set_value");

        _typeGetType = (delegate* unmanaged[Cdecl]<IntPtr, int>)Get(libIl2CppHandle, "il2cpp_type_get_type");
        _typeGetClassOrElementClass = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_type_get_class_or_element_class");
        _objectGetClass = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_object_get_class");
        _objectUnbox = (delegate* unmanaged[Cdecl]<IntPtr, void*>)Get(libIl2CppHandle, "il2cpp_object_unbox");
        _valueBox = (delegate* unmanaged[Cdecl]<IntPtr, void*, IntPtr>)Get(libIl2CppHandle, "il2cpp_value_box");
        _objectGetVirtualMethod = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)Get(libIl2CppHandle, "il2cpp_object_get_virtual_method");
        _runtimeInvoke = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void**, IntPtr*, IntPtr>)Get(libIl2CppHandle, "il2cpp_runtime_invoke");

        _stringLength = (delegate* unmanaged[Cdecl]<IntPtr, int>)Get(libIl2CppHandle, "il2cpp_string_length");
        _stringChars = (delegate* unmanaged[Cdecl]<IntPtr, char*>)Get(libIl2CppHandle, "il2cpp_string_chars");
        _stringNewUtf16 = (delegate* unmanaged[Cdecl]<char*, int, IntPtr>)Get(libIl2CppHandle, "il2cpp_string_new_utf16");
        _gcHandleNew = (delegate* unmanaged[Cdecl]<IntPtr, byte, uint>)GetOptional(libIl2CppHandle, "il2cpp_gchandle_new");
    }

    static IntPtr Get(IntPtr handle, string symbol)
    {
        if (!NativeLibrary.TryGetExport(handle, symbol, out IntPtr addr))
            throw new EntryPointNotFoundException($"Export '{symbol}' was not found in libil2cpp.so.");
        return addr;
    }

    static IntPtr GetOptional(IntPtr handle, string symbol)
        => NativeLibrary.TryGetExport(handle, symbol, out IntPtr addr) ? addr : IntPtr.Zero;

    public void EnsureThreadAttached()
    {
        if (_threadAttach == null) return;
        IntPtr domain = _domainGet();
        if (domain != IntPtr.Zero)
            _threadAttach(domain);
    }

    public string? ReadString(IntPtr strPtr)
    {
        if (strPtr == IntPtr.Zero) return null;
        int len = _stringLength(strPtr);
        if (len == 0) return string.Empty;
        char* chars = _stringChars(strPtr);
        return chars == null ? string.Empty : new string(chars, 0, len);
    }

    public IntPtr NewString(string? text)
    {
        if (text == null) return IntPtr.Zero;
        fixed (char* ptr = text)
        {
            return _stringNewUtf16(ptr, text.Length);
        }
    }

    public uint GcHandleNew(IntPtr obj, bool pinned = false)
    {
        if (obj == IntPtr.Zero || _gcHandleNew == null) return 0;
        return _gcHandleNew(obj, pinned ? (byte)1 : (byte)0);
    }

    public IntPtr NewRootedString(string text)
    {
        IntPtr ptr = NewString(text);
        if (ptr != IntPtr.Zero)
            GcHandleNew(ptr, pinned: false);
        return ptr;
    }

    public IntPtr FindImage(string assemblyOrImageName)
    {
        IntPtr domain = _domainGet();
        if (domain == IntPtr.Zero) return IntPtr.Zero;

        nuint count = 0;
        IntPtr* assemblies = _domainGetAssemblies(domain, &count);
        string wantedFile = assemblyOrImageName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assemblyOrImageName
            : assemblyOrImageName + ".dll";
        string wantedStem = Path.GetFileNameWithoutExtension(wantedFile);

        for (nuint i = 0; i < count; i++)
        {
            IntPtr img = _assemblyGetImage(assemblies[i]);
            if (img == IntPtr.Zero) continue;
            string? name = Marshal.PtrToStringUTF8((IntPtr)_imageGetName(img));
            if (name == null) continue;
            if (string.Equals(name, wantedFile, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileNameWithoutExtension(name), wantedStem, StringComparison.OrdinalIgnoreCase))
            {
                return img;
            }
        }
        return IntPtr.Zero;
    }

    public IntPtr FindClass(string assemblyName, string ns, string typeName)
    {
        IntPtr img = FindImage(assemblyName);
        if (img == IntPtr.Zero) return IntPtr.Zero;

        string normalized = typeName.Replace('/', '+');
        string[] parts = normalized.Split('+');
        IntPtr klass = ClassFromNameUtf8(img, ns, parts[0]);
        for (int i = 1; i < parts.Length && klass != IntPtr.Zero; i++)
            klass = FindNestedClass(klass, parts[i]);
        return klass;
    }

    IntPtr ClassFromNameUtf8(IntPtr img, string ns, string name)
    {
        byte* nsPtr = (byte*)Marshal.StringToCoTaskMemUTF8(ns);
        byte* typePtr = (byte*)Marshal.StringToCoTaskMemUTF8(name);
        try
        {
            return _classFromName(img, nsPtr, typePtr);
        }
        finally
        {
            Marshal.FreeCoTaskMem((IntPtr)nsPtr);
            Marshal.FreeCoTaskMem((IntPtr)typePtr);
        }
    }

    IntPtr FindNestedClass(IntPtr declaringClass, string nestedName)
    {
        IntPtr iter = IntPtr.Zero;
        IntPtr nested;
        while ((nested = _classGetNestedTypes(declaringClass, &iter)) != IntPtr.Zero)
        {
            string? name = ClassGetName(nested);
            if (string.Equals(name, nestedName, StringComparison.Ordinal))
                return nested;
        }
        return IntPtr.Zero;
    }

    public IntPtr ClassGetParent(IntPtr klass) => klass == IntPtr.Zero ? IntPtr.Zero : _classGetParent(klass);
    public string? ClassGetName(IntPtr klass) => klass == IntPtr.Zero ? null : Marshal.PtrToStringUTF8((IntPtr)_classGetName(klass));
    public string? ClassGetNamespace(IntPtr klass) => klass == IntPtr.Zero ? null : Marshal.PtrToStringUTF8((IntPtr)_classGetNamespace(klass));
    public IntPtr ObjectGetClass(IntPtr obj) => obj == IntPtr.Zero ? IntPtr.Zero : _objectGetClass(obj);
    public void* ObjectUnbox(IntPtr obj) => obj == IntPtr.Zero ? null : _objectUnbox(obj);
    public IntPtr ValueBox(IntPtr klass, void* data) => _valueBox(klass, data);
    public bool ClassIsValueType(IntPtr klass) => klass != IntPtr.Zero && _classIsValueType != null && _classIsValueType(klass) != 0;
    public bool ClassIsEnum(IntPtr klass) => klass != IntPtr.Zero && _classIsEnum != null && _classIsEnum(klass) != 0;
    public IntPtr ClassGetElementClass(IntPtr klass) => klass != IntPtr.Zero && _classGetElementClass != null ? _classGetElementClass(klass) : IntPtr.Zero;

    public IntPtr FindMethodInfo(string assemblyName, string ns, string typeName, string methodName, int paramCount, uint methodToken = 0)
    {
        IntPtr klass = FindClass(assemblyName, ns, typeName);
        if (klass == IntPtr.Zero) return IntPtr.Zero;

        IntPtr iter = IntPtr.Zero;
        IntPtr method;
        IntPtr firstFallback = IntPtr.Zero;
        while ((method = _classGetMethods(klass, &iter)) != IntPtr.Zero)
        {
            if (methodToken != 0 && _methodGetToken(method) == methodToken)
                return method;

            if (firstFallback != IntPtr.Zero) continue;
            string? name = Marshal.PtrToStringUTF8((IntPtr)_methodGetName(method));
            if (!string.Equals(name, methodName, StringComparison.Ordinal))
                continue;
            if (paramCount >= 0 && (int)_methodGetParamCount(method) != paramCount)
                continue;
            firstFallback = method;
        }
        return firstFallback;
    }

    public IntPtr ClassGetFieldFromName(IntPtr klass, string name)
    {
        byte* ptr = (byte*)Marshal.StringToCoTaskMemUTF8(name);
        try { return _classGetFieldFromName(klass, ptr); }
        finally { Marshal.FreeCoTaskMem((IntPtr)ptr); }
    }

    public IntPtr ClassGetMethodFromName(IntPtr klass, string name, int argsCount)
    {
        byte* ptr = (byte*)Marshal.StringToCoTaskMemUTF8(name);
        try { return _classGetMethodFromName(klass, ptr, argsCount); }
        finally { Marshal.FreeCoTaskMem((IntPtr)ptr); }
    }

    public IntPtr ClassGetMethods(IntPtr klass, ref IntPtr iter)
    {
        fixed (IntPtr* pIter = &iter)
            return _classGetMethods(klass, pIter);
    }

    public string? MethodGetName(IntPtr method) => Marshal.PtrToStringUTF8((IntPtr)_methodGetName(method));
    public uint MethodGetParamCount(IntPtr method) => _methodGetParamCount(method);
    public IntPtr MethodGetParam(IntPtr method, uint index) => _methodGetParam(method, index);
    public IntPtr MethodGetReturnType(IntPtr method) => _methodGetReturnType(method);
    public uint MethodGetFlags(IntPtr method) { uint iflags = 0; return _methodGetFlags(method, &iflags); }
    public IntPtr ObjectGetVirtualMethod(IntPtr obj, IntPtr method) => _objectGetVirtualMethod(obj, method);

    public int FieldGetFlags(IntPtr field) => _fieldGetFlags(field);
    public bool FieldIsStatic(IntPtr field) => (_fieldGetFlags(field) & FieldAttrStatic) != 0;
    public IntPtr FieldGetType(IntPtr field) => _fieldGetType(field);
    public void FieldGetValue(IntPtr obj, IntPtr field, void* value) => _fieldGetValue(obj, field, value);
    public void FieldSetValue(IntPtr obj, IntPtr field, void* value) => _fieldSetValue(obj, field, value);
    public void FieldSetValueObject(IntPtr obj, IntPtr field, IntPtr value)
    {
        if (_fieldSetValueObject != null) _fieldSetValueObject(obj, field, value);
        else _fieldSetValue(obj, field, (void*)value);
    }
    public void FieldStaticGetValue(IntPtr field, void* value) => _fieldStaticGetValue(field, value);
    public void FieldStaticSetValue(IntPtr field, void* value) => _fieldStaticSetValue(field, value);

    public Il2CppTypeEnum TypeGetKind(IntPtr il2cppType) => (Il2CppTypeEnum)_typeGetType(il2cppType);
    public IntPtr TypeGetClassOrElementClass(IntPtr il2cppType) => _typeGetClassOrElementClass(il2cppType);

    public IntPtr RuntimeInvoke(IntPtr method, IntPtr obj, void** paramArray, out IntPtr exception)
    {
        IntPtr exc = IntPtr.Zero;
        IntPtr ret = _runtimeInvoke(method, obj, paramArray, &exc);
        exception = exc;
        return ret;
    }

    /// Reads MethodInfo::methodPointer (always the first pointer-sized field of Il2CppMethodInfo).
    public static IntPtr ReadMethodPointer(IntPtr methodInfo)
        => methodInfo == IntPtr.Zero ? IntPtr.Zero : *(IntPtr*)methodInfo;
}
