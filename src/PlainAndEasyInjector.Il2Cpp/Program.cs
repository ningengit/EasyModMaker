namespace PlainAndEasyInjector.Il2Cpp;

internal static class CliProgram
{
    static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        return args[0] switch
        {
            "pack" => RunPack(args[1..]),
            "gen-stubs" => RunGenStubs(args[1..]),
            _ => PrintUsage(),
        };
    }

    static int PrintUsage()
    {
        Console.Error.WriteLine(
            "Usage:\n" +
            "  PlainAndEasyInjector.Il2Cpp pack --input <dir> --output <signed.apk> --native-dir <dir> --shadowhook <libshadowhook.so> --coreclr-dir <dir> --runtime-dll <dll> --mod-dll <dll> [--keystore <path>] --hook <...>\n" +
            "  PlainAndEasyInjector.Il2Cpp gen-stubs --input <dir> --output <stubsDir>");
        return 1;
    }

    static int RunGenStubs(string[] args)
    {
        string? input = null, output = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--input": input = Next(); break;
                case "--output": output = Next(); break;
                default: throw new ArgumentException($"Unknown option: {a}");
            }
        }

        Il2CppStubGenerator.GenerateStubs(
            Require(input, "--input"),
            Require(output, "--output"));
        return 0;
    }

    static int RunPack(string[] args)
    {
        string? input = null, output = null, nativeDir = null, shadowhook = null, coreclrDir = null, runtimeDll = null, keystore = null;
        var modDlls = new List<string>();
        var hooks = new List<HookSpec>();

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--input": input = Next(); break;
                case "--output": output = Next(); break;
                case "--native-dir": nativeDir = Next(); break;
                case "--shadowhook": shadowhook = Next(); break;
                case "--coreclr-dir": coreclrDir = Next(); break;
                case "--runtime-dll": runtimeDll = Next(); break;
                case "--mod-dll": modDlls.Add(Next()); break;
                case "--keystore": keystore = Next(); break;
                case "--hook":
                    string raw = Next();
                    string[] parts = raw.Split(':');
                    if (parts.Length != 9)
                        throw new ArgumentException($"Invalid --hook spec '{raw}': expected 9 ':'-separated fields.");
                    hooks.Add(new HookSpec(
                        parts[0], parts[1], parts[2], parts[3],
                        int.Parse(parts[4]), parts[5], parts[6], parts[7], parts[8]));
                    break;
                default:
                    throw new ArgumentException($"Unknown option: {a}");
            }
        }

        string outApk = Require(output, "--output");
        var opts = new AndroidPackOptions(
            InputDirectory: Require(input, "--input"),
            OutputApkPath: outApk,
            NativeBuildDir: Require(nativeDir, "--native-dir"),
            ShadowHookSoPath: Require(shadowhook, "--shadowhook"),
            CoreClrRuntimeDir: Require(coreclrDir, "--coreclr-dir"),
            RuntimeDllPath: Require(runtimeDll, "--runtime-dll"),
            ModDllPaths: modDlls,
            KeystorePath: keystore ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outApk))!, "debug.keystore"),
            Hooks: hooks);

        AndroidApkPackager.Pack(opts);
        return 0;
    }

    static string Require(string? v, string flag) => !string.IsNullOrWhiteSpace(v) ? v : throw new ArgumentException($"Missing required option {flag}.");
}
