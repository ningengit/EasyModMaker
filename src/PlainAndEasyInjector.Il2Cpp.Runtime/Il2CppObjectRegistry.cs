using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

internal sealed record Il2CppNativeRef(IntPtr Pointer, IntPtr ClassPtr);

internal sealed class Il2CppObjectProxy
{
}

internal static class Il2CppObjectRegistry
{
    static readonly ConditionalWeakTable<object, Il2CppNativeRef> NativeRefs = new();
    static readonly ConcurrentDictionary<Type, IntPtr> ClassCache = new();
    static readonly ConcurrentDictionary<Type, Type> ConcreteTypeCache = new();
    static readonly ConcurrentDictionary<(string Ns, string Name), Type?> LoadedStubTypeCache = new();

    static readonly ModuleBuilder ProxyModule = AssemblyBuilder
        .DefineDynamicAssembly(new AssemblyName("PaeIl2CppProxies"), AssemblyBuilderAccess.Run)
        .DefineDynamicModule("PaeIl2CppProxies");

    public static object? Wrap(IntPtr ptr, Type? expectedType, Il2CppApi? api)
    {
        if (ptr == IntPtr.Zero)
            return null;
        if (expectedType == typeof(IntPtr))
            return ptr;

        IntPtr klass = api != null ? api.ObjectGetClass(ptr) : IntPtr.Zero;
        Type? targetType = null;

        if (expectedType != null && expectedType != typeof(object) && expectedType != typeof(string))
        {
            if (api != null && TryFindRuntimeStubType(klass, api) is { } runtimeType && expectedType.IsAssignableFrom(runtimeType) && !runtimeType.IsAbstract)
            {
                targetType = runtimeType;
            }
            else
            {
                targetType = GetInstantiableType(expectedType);
            }
        }
        else if (api != null)
        {
            if (TryFindRuntimeStubType(klass, api) is { } runtimeType && !runtimeType.IsAbstract && !runtimeType.IsInterface)
                targetType = runtimeType;
        }

        if (targetType == typeof(string) && api != null)
            return api.ReadString(ptr);

        object instance = targetType != null
            ? RuntimeHelpers.GetUninitializedObject(targetType)
            : new Il2CppObjectProxy();

        NativeRefs.AddOrUpdate(instance, new Il2CppNativeRef(ptr, klass));
        return instance;
    }

    public static bool TryGetNativeRef(object? obj, out Il2CppNativeRef nativeRef)
    {
        if (obj != null)
            return NativeRefs.TryGetValue(obj, out nativeRef!);
        nativeRef = null!;
        return false;
    }

    public static IntPtr Unwrap(object? obj)
    {
        if (obj == null) return IntPtr.Zero;
        if (obj is IntPtr ptr) return ptr;
        if (TryGetNativeRef(obj, out var nativeRef))
            return nativeRef.Pointer;
        throw new InvalidOperationException($"Object of type '{obj.GetType().FullName}' is not backed by an IL2CPP object pointer.");
    }

    public static IntPtr ResolveIl2CppClass(Type clrType, Il2CppApi api)
    {
        return ClassCache.GetOrAdd(clrType, t =>
        {
            var top = t;
            var stack = new Stack<string>();
            while (top.DeclaringType != null)
            {
                stack.Push(top.Name);
                top = top.DeclaringType;
            }
            stack.Push(top.Name);

            string ns = top.Namespace ?? "";
            string typeName = string.Join("+", stack);
            string asmName = t.Assembly.GetName().Name ?? "";

            IntPtr klass = api.FindClass(asmName, ns, typeName);
            if (klass == IntPtr.Zero && (asmName.StartsWith("System.", StringComparison.Ordinal) || asmName == "System.Private.CoreLib"))
                klass = api.FindClass("mscorlib", ns, typeName);
            return klass;
        });
    }

    static Type? TryFindRuntimeStubType(IntPtr klass, Il2CppApi api)
    {
        if (klass == IntPtr.Zero) return null;
        string? name = api.ClassGetName(klass);
        if (string.IsNullOrEmpty(name)) return null;
        string ns = api.ClassGetNamespace(klass) ?? "";

        return LoadedStubTypeCache.GetOrAdd((ns, name), key =>
        {
            string fullName = string.IsNullOrEmpty(key.Ns) ? key.Name : $"{key.Ns}.{key.Name}";
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm.IsDynamic) continue;
                var asmName = asm.GetName().Name ?? "";
                if (asmName.StartsWith("System", StringComparison.Ordinal) || asmName.StartsWith("Microsoft", StringComparison.Ordinal))
                    continue;
                if (asm.GetType(fullName, throwOnError: false) is { } found)
                    return found;
            }
            return null;
        });
    }

    static Type GetInstantiableType(Type target)
    {
        if (!target.IsAbstract && !target.IsInterface)
            return target;

        return ConcreteTypeCache.GetOrAdd(target, t =>
        {
            if (t.IsInterface)
            {
                var tb = ProxyModule.DefineType(
                    $"PaeProxy_{Guid.NewGuid():N}",
                    TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
                    typeof(object),
                    new[] { t });
                foreach (var ifaceMethod in GetAllInterfaceMethods(t))
                    EmitThrowStubOverride(tb, ifaceMethod);
                return tb.CreateType()!;
            }

            var sub = ProxyModule.DefineType(
                $"PaeProxy_{Guid.NewGuid():N}",
                TypeAttributes.Public | TypeAttributes.Class,
                t);
            foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (m.IsAbstract)
                    EmitThrowStubOverride(sub, m);
            }
            return sub.CreateType()!;
        });
    }

    static IEnumerable<MethodInfo> GetAllInterfaceMethods(Type iface)
    {
        var seen = new HashSet<MethodInfo>();
        foreach (var m in iface.GetMethods())
            if (seen.Add(m)) yield return m;
        foreach (var parent in iface.GetInterfaces())
            foreach (var m in parent.GetMethods())
                if (seen.Add(m)) yield return m;
    }

    static void EmitThrowStubOverride(TypeBuilder tb, MethodInfo target)
    {
        var ps = target.GetParameters().Select(p => p.ParameterType).ToArray();
        var attrs = (target.Attributes & ~(MethodAttributes.Abstract | MethodAttributes.NewSlot)) | MethodAttributes.Virtual;
        var mb = tb.DefineMethod(target.Name, attrs, target.ReturnType, ps);
        var il = mb.GetILGenerator();
        il.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Throw);
        tb.DefineMethodOverride(mb, target);
    }
}
