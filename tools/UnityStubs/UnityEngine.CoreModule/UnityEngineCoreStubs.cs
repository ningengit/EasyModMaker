namespace UnityEngine;

public class Object
{
    public string name { get; set; } = string.Empty;

    public static void DontDestroyOnLoad(Object target) { }
}

public class Texture : Object
{
    public virtual int width { get; set; }
    public virtual int height { get; set; }
}

public sealed class Texture2D : Texture
{
}

public sealed class Sprite : Object
{
}

public enum LogType
{
    Error = 0,
    Assert = 1,
    Warning = 2,
    Log = 3,
    Exception = 4,
}

public enum RuntimePlatform
{
    OSXEditor = 0,
    OSXPlayer = 1,
    WindowsPlayer = 2,
    OSXWebPlayer = 3,
    OSXDashboardPlayer = 4,
    WindowsWebPlayer = 5,
    WindowsEditor = 7,
    IPhonePlayer = 8,
    PS3 = 9,
    XBOX360 = 10,
    Android = 11,
    NaCl = 12,
    LinuxPlayer = 13,
    FlashPlayer = 15,
    LinuxEditor = 16,
    WebGLPlayer = 17,
    MetroPlayerX86 = 18,
    WSAPlayerX86 = 18,
    MetroPlayerX64 = 19,
    WSAPlayerX64 = 19,
    MetroPlayerARM = 20,
    WSAPlayerARM = 20,
    WP8Player = 21,
    BlackBerryPlayer = 22,
    TizenPlayer = 23,
    PSP2 = 24,
    PS4 = 25,
    PSM = 26,
    XboxOne = 27,
    SamsungTVPlayer = 28,
    WiiU = 30,
    tvOS = 31,
    Switch = 32,
    Lumin = 33,
    Stadia = 34,
    CloudRendering = 35,
    GameCoreScarlett = -1,
    GameCoreXboxSeries = 36,
    GameCoreXboxOne = 37,
    PS5 = 38,
    EmbeddedLinuxArm64 = 39,
    EmbeddedLinuxArm32 = 40,
    EmbeddedLinuxX64 = 41,
    EmbeddedLinuxX86 = 42,
    LinuxServer = 43,
    WindowsServer = 44,
    OSXServer = 45,
}

public class Application
{
    public static string dataPath => string.Empty;
    public static string streamingAssetsPath => string.Empty;
    public static string unityVersion => string.Empty;
    public static string productName => string.Empty;
    public static RuntimePlatform platform => default;

    public delegate void LogCallback(string condition, string stackTrace, LogType type);

    public static event LogCallback? logMessageReceived
    {
        add { }
        remove { }
    }

    public static event LogCallback? logMessageReceivedThreaded
    {
        add { }
        remove { }
    }

    public static void DontDestroyOnLoad(Object o) { }
}

public class Debug
{
    public static void Log(object message) { }
    public static void Log(object message, Object context) { }
    public static void LogWarning(object message) { }
    public static void LogWarning(object message, Object context) { }
    public static void LogError(object message) { }
    public static void LogError(object message, Object context) { }
}
