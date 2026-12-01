using System.Runtime.InteropServices;

namespace PlainAndEasyInjector.Il2Cpp.Runtime;

[StructLayout(LayoutKind.Sequential)]
internal struct PaeNativeBridgeContext
{
    public uint StructSize;
    public IntPtr LibIl2CppHandle;
    public IntPtr LibIl2CppBase;
    public IntPtr PaeDirUtf8;
    public IntPtr HookFuncAddr;
    public IntPtr UnhookFunc;
    public IntPtr LogFn;
}

public static class PaeAndroidLog
{
    const int AndroidLogInfo = 4;
    const int AndroidLogWarn = 5;
    const int AndroidLogError = 6;

    static readonly Lock LogGate = new();
    static unsafe delegate* unmanaged[Cdecl]<int, byte*, void> _nativeLog;
    static string? _logFilePath;

    internal static unsafe void Configure(IntPtr nativeLogPtr, string paeDir)
    {
        _nativeLog = (delegate* unmanaged[Cdecl]<int, byte*, void>)nativeLogPtr;
        _logFilePath = Path.Combine(paeDir, "LogOutput.log");
        try
        {
            File.WriteAllText(_logFilePath, $"[{DateTime.UtcNow:O}] PlainAndEasyInjector.Il2Cpp.Runtime log started\n");
        }
        catch
        {
            // Ignore file logging failure; logcat remains primary.
        }
    }

    public static void Info(string message) => Write(AndroidLogInfo, "[PAE] " + message);
    public static void Warn(string message) => Write(AndroidLogWarn, "[PAE] WARN: " + message);
    public static void Error(string message) => Write(AndroidLogError, "[PAE] ERROR: " + message);

    static unsafe void Write(int priority, string message)
    {
        lock (LogGate)
        {
            if (_nativeLog != null)
            {
                byte* ptr = (byte*)Marshal.StringToCoTaskMemUTF8(message);
                try
                {
                    _nativeLog(priority, ptr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem((IntPtr)ptr);
                }
            }
            else
            {
                Console.WriteLine(message);
            }

            if (_logFilePath != null)
            {
                try
                {
                    File.AppendAllText(_logFilePath, $"[{DateTime.UtcNow:O}] {message}\n");
                }
                catch
                {
                    // Best effort only.
                }
            }
        }
    }
}

internal sealed class NativeBridge
{
    readonly unsafe delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr*, int*, IntPtr> _hookFuncAddr;

    public IntPtr LibIl2CppHandle { get; }
    public IntPtr LibIl2CppBase { get; }
    public string PaeDir { get; }

    public unsafe NativeBridge(PaeNativeBridgeContext* ctx)
    {
        if (ctx == null) throw new ArgumentNullException(nameof(ctx));
        uint expected = (uint)Marshal.SizeOf<PaeNativeBridgeContext>();
        if (ctx->StructSize < expected)
            throw new InvalidDataException($"Bridge struct size mismatch: got {ctx->StructSize}, expected >= {expected}.");

        LibIl2CppHandle = ctx->LibIl2CppHandle;
        LibIl2CppBase = ctx->LibIl2CppBase;
        PaeDir = Marshal.PtrToStringUTF8(ctx->PaeDirUtf8) ?? throw new InvalidDataException("Bridge PaeDir was null.");
        _hookFuncAddr = (delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr*, int*, IntPtr>)ctx->HookFuncAddr;
        PaeAndroidLog.Configure(ctx->LogFn, PaeDir);
    }

    public unsafe IntPtr HookAddress(IntPtr targetAddr, IntPtr detourAddr, out IntPtr originalTrampoline, out int errNo)
    {
        IntPtr orig = IntPtr.Zero;
        int err = 0;
        IntPtr stub = _hookFuncAddr(targetAddr, detourAddr, &orig, &err);
        originalTrampoline = orig;
        errNo = err;
        return stub;
    }
}
