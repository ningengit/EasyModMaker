#if NET
using System.Reflection;
using Mono.Cecil;
using Xunit;

namespace AssetBundleModifier.Tests;

public sealed class UnityStubSignatureTests
{
    private static string? GetMetadata(string key)
        => typeof(UnityStubSignatureTests).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))
            ?.Value;

    private static string? ResolveRealManagedDir()
    {
        string? env = Environment.GetEnvironmentVariable("GAME_MANAGED_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;
        return null;
    }

    private static string ResolveStubPath(string assemblyFileName)
    {
        string root = GetMetadata("EasyModMakerRoot")
            ?? throw new InvalidOperationException("Missing EasyModMakerRoot metadata attribute.");
        string config = GetMetadata("BuildConfiguration") ?? "Debug";
        string stem = Path.GetFileNameWithoutExtension(assemblyFileName);

        string candidate = Path.Combine(root, "tools", "UnityStubs", stem, "bin", config, "netstandard2.1", assemblyFileName);
        if (File.Exists(candidate)) return candidate;

        string fallback = Path.Combine(root, "tools", "UnityStubs", stem, "bin", "Debug", "netstandard2.1", assemblyFileName);
        if (File.Exists(fallback)) return fallback;

        throw new FileNotFoundException($"Compiled stub assembly '{assemblyFileName}' not found at '{candidate}' or '{fallback}'.");
    }

    [Theory]
    [InlineData("UnityEngine.CoreModule.dll")]
    [InlineData("UnityEngine.AudioModule.dll")]
    public void StubTypesAndMembersMatchRealUnityAssembly(string dllName)
    {
        string? managedDir = ResolveRealManagedDir();
        Assert.SkipWhen(managedDir == null, "GAME_MANAGED_DIR is not set; skipping real-Unity stub signature check.");

        string realPath = Path.Combine(managedDir!, dllName);
        Assert.True(File.Exists(realPath), $"Expected real Unity DLL at '{realPath}'.");
        string stubPath = ResolveStubPath(dllName);

        using var realAsm = AssemblyDefinition.ReadAssembly(realPath);
        using var stubAsm = AssemblyDefinition.ReadAssembly(stubPath);

        Assert.Equal(realAsm.Name.Name, stubAsm.Name.Name);
        Assert.Equal(realAsm.Name.Version, stubAsm.Name.Version);

        foreach (TypeDefinition stubType in stubAsm.MainModule.Types)
        {
            if (stubType.Name == "<Module>" || !stubType.IsPublic && !stubType.IsNestedPublic)
                continue;

            VerifyTypeRecursive(stubType, realAsm.MainModule.GetType(stubType.FullName), dllName);
        }
    }

    private static void VerifyTypeRecursive(TypeDefinition stubType, TypeDefinition? realType, string dllName)
    {
        Assert.True(realType != null, $"Missing type '{stubType.FullName}' in real '{dllName}'.");
        Assert.Equal(realType!.BaseType?.FullName, stubType.BaseType?.FullName);
        Assert.Equal(realType.IsEnum, stubType.IsEnum);
        Assert.Equal(realType.IsValueType, stubType.IsValueType);
        Assert.Equal(realType.IsSealed, stubType.IsSealed);
        Assert.Equal(realType.IsAbstract, stubType.IsAbstract);

        if (stubType.IsEnum)
        {
            foreach (FieldDefinition sf in stubType.Fields.Where(f => f.HasConstant))
            {
                FieldDefinition? rf = realType.Fields.FirstOrDefault(f => f.HasConstant && f.Name == sf.Name);
                Assert.True(rf != null, $"Missing enum member '{stubType.FullName}.{sf.Name}' in real '{dllName}'.");
                Assert.Equal(Convert.ToInt64(rf!.Constant), Convert.ToInt64(sf.Constant));
            }
        }

        foreach (PropertyDefinition sp in stubType.Properties)
        {
            PropertyDefinition? rp = realType.Properties.FirstOrDefault(p => p.Name == sp.Name);
            Assert.True(rp != null, $"Missing property '{stubType.FullName}.{sp.Name}' in real '{dllName}'.");
            Assert.Equal(rp!.PropertyType.FullName, sp.PropertyType.FullName);
            Assert.Equal(rp.GetMethod != null, sp.GetMethod != null);
            Assert.Equal(rp.SetMethod != null, sp.SetMethod != null);
        }

        foreach (EventDefinition se in stubType.Events)
        {
            EventDefinition? re = realType.Events.FirstOrDefault(e => e.Name == se.Name);
            Assert.True(re != null, $"Missing event '{stubType.FullName}.{se.Name}' in real '{dllName}'.");
            Assert.Equal(re!.EventType.FullName, se.EventType.FullName);
        }

        foreach (MethodDefinition sm in stubType.Methods.Where(m => m.IsPublic && !m.IsConstructor))
        {
            MethodDefinition? rm = realType.Methods.FirstOrDefault(m =>
                m.IsPublic &&
                m.Name == sm.Name &&
                m.IsStatic == sm.IsStatic &&
                m.ReturnType.FullName == sm.ReturnType.FullName &&
                m.Parameters.Count == sm.Parameters.Count &&
                m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(sm.Parameters.Select(p => p.ParameterType.FullName)));

            Assert.True(
                rm != null,
                $"Method '{stubType.FullName}.{sm.Name}({string.Join(", ", sm.Parameters.Select(p => p.ParameterType.FullName))}) -> {sm.ReturnType.FullName}' did not match any real overload in '{dllName}'.");
            Assert.Equal(rm!.IsVirtual, sm.IsVirtual);
        }

        foreach (TypeDefinition nestedStub in stubType.NestedTypes.Where(t => t.IsNestedPublic))
        {
            TypeDefinition? nestedReal = realType.NestedTypes.FirstOrDefault(t => t.Name == nestedStub.Name);
            VerifyTypeRecursive(nestedStub, nestedReal, dllName);
        }
    }
}
#endif
