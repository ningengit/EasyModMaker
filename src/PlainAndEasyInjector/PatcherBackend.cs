namespace PlainAndEasyInjector;

/// <summary>How arguments are forwarded to a registered hook delegate.</summary>
public enum HookArgMode
{
    None,
    ByValue,
    ByRef,
    Dictionary
}

/// <summary>Describes a method hook registered through <see cref="Patcher"/> for an external runtime backend.</summary>
public sealed class HookRegistration
{
    public HookRegistration(string methodName, Delegate hookDelegate)
    {
        MethodName = methodName;
        HookDelegate = hookDelegate;
    }

    public Type? TargetClrType { get; set; }
    public string? TargetTypeName { get; set; }
    public string MethodName { get; }
    public string[]? ExplicitArgTypeNames { get; set; }
    public Type[]? HookArgTypes { get; set; }
    public Type? HookReturnType { get; set; }
    public bool AllowVoidForBool { get; set; }
    public Delegate HookDelegate { get; }
    public bool IsBefore { get; set; }
    public bool ReturnsValue { get; set; }
    public HookArgMode ArgMode { get; set; }
    public bool HasSelf { get; set; }
}

/// <summary>Describes a method-scoped string literal replacement registered through <see cref="Patcher"/> for an external backend.</summary>
public sealed class StringLiteralPatchRegistration
{
    public StringLiteralPatchRegistration(string methodName, string from, string to, Occurrence which, int[] positions)
    {
        MethodName = methodName;
        From = from;
        To = to;
        Which = which;
        Positions = positions;
    }

    public Type? TargetClrType { get; set; }
    public string? TargetTypeName { get; set; }
    public string MethodName { get; }
    public string[]? ExplicitArgTypeNames { get; set; }
    public string From { get; }
    public string To { get; }
    public Occurrence Which { get; }
    public int[] Positions { get; }
}

/// <summary>Pluggable backend (e.g. Android IL2CPP) behind <see cref="Patcher"/>.</summary>
public interface IPatcherBackend : IDisposable
{
    void AddHook(HookRegistration request);
    int SetStringInMethod(StringLiteralPatchRegistration request);
    void AddRunAtGameStart(Action hook, string? name);
    string? Save(string? outputDir, bool copyGameFiles);
    bool Install();
}

/// <summary>Factory capable of recognizing and opening a target path for an external <see cref="IPatcherBackend"/>.</summary>
public interface IPatcherBackendFactory
{
    bool CanOpen(string path);
    IPatcherBackend Open(string path);
}

/// <summary>Runtime backend for <see cref="MemberAccess"/> when inspecting foreign runtime objects (such as IL2CPP objects).</summary>
public interface IMemberAccessBackend
{
    bool TryGetMember(object target, string name, out object? value);
    bool TrySetMember(object target, string name, object? value);
    bool TryGetStatic(Type type, string name, out object? value);
    bool TrySetStatic(Type type, string name, object? value);
    bool TryCallMethod(object target, string name, object?[] args, out object? result);
}
