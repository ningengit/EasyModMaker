using System.Text.Json.Serialization;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

public enum Il2CppAbiKind
{
    Void = 0,
    Bool = 1,
    I1 = 2,
    U1 = 3,
    I2 = 4,
    U2 = 5,
    Char = 6,
    I4 = 7,
    U4 = 8,
    I8 = 9,
    U8 = 10,
    R4 = 11,
    R8 = 12,
    IntPtr = 13,
    UIntPtr = 14,
    String = 15,
    Object = 16,
    ByRef = 17,
}

public sealed class ParamSpec
{
    public string Name { get; set; } = "";
    public string TypeName { get; set; } = "";
    public Il2CppAbiKind AbiKind { get; set; } = Il2CppAbiKind.Object;
    public Il2CppAbiKind ElementKind { get; set; } = Il2CppAbiKind.Object;
    public bool IsByRef { get; set; }
    public bool IsOut { get; set; }
    public bool IsReadOnly { get; set; }
}

public sealed class HookManifest
{
    public int Version { get; set; } = 2;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ModName { get; set; }
    public List<HookEntry> Hooks { get; set; } = new();
    public List<StartupHookEntry> StartupHooks { get; set; } = new();
    public List<StringSlotOverrideEntry> StringSlotOverrides { get; set; } = new();
}

public sealed class StringSlotOverrideEntry
{
    public string Assembly { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string MethodName { get; set; } = "";
    public uint MethodToken { get; set; }
    public int ParamCount { get; set; }
    public List<ParamSpec> Parameters { get; set; } = new();
    public string ReturnType { get; set; } = "System.Void";
    public Il2CppAbiKind ReturnKind { get; set; } = Il2CppAbiKind.Void;
    public bool IsStatic { get; set; }
    public ulong MethodRva { get; set; }
    public bool IsFolded { get; set; }
    public ulong SlotRva { get; set; }
    public int StringLiteralIndex { get; set; }
    public string OriginalText { get; set; } = "";
    public string ReplacementText { get; set; } = "";
}

public sealed class StartupHookEntry
{
    public string Name { get; set; } = "";
    public string HookAssembly { get; set; } = "";
    public string HookType { get; set; } = "";
    public string HookMethod { get; set; } = "";
    public uint HookMethodToken { get; set; }
    public string? SingletonField { get; set; }
    [JsonIgnore] public string? ModName { get; set; }
    [JsonIgnore] public string? ModDir { get; set; }
}

public sealed class HookEntry
{
    public string Assembly { get; set; } = "";
    public string Namespace { get; set; } = "";
    public string TypeName { get; set; } = "";
    public string MethodName { get; set; } = "";
    public uint MethodToken { get; set; }
    public int ParamCount { get; set; }
    public List<ParamSpec> Parameters { get; set; } = new();
    public string ReturnType { get; set; } = "System.Void";
    public Il2CppAbiKind ReturnKind { get; set; } = Il2CppAbiKind.Void;
    public bool IsStatic { get; set; }
    public ulong Rva { get; set; }
    public bool IsFolded { get; set; }
    public string Kind { get; set; } = "After"; // "Before" | "After"
    public string ArgMode { get; set; } = "None"; // "None" | "ByValue" | "ByRef" | "Dictionary"
    public bool HasSelf { get; set; } = true;
    public bool ReturnsValue { get; set; }
    public string HookAssembly { get; set; } = "";
    public string HookType { get; set; } = "";
    public string HookMethod { get; set; } = "";
    public uint HookMethodToken { get; set; }
    public string? SingletonField { get; set; }
    [JsonIgnore] public string? ModName { get; set; }
    [JsonIgnore] public string? ModDir { get; set; }
}
