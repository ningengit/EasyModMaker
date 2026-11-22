namespace AssetBundleModifier.Generator;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "-h" or "--help" or "/?")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        try
        {
            return command switch
            {
                "sync-types" => RunSyncTypes(args),
                "get" => RunGet(args),
                _ => InvalidUsage($"Unknown command '{args[0]}'.")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static int RunSyncTypes(string[] args)
    {
        string? game = GetArg(args, "--game");
        string? configPath = GetArg(args, "--config");
        string? outOverride = GetArg(args, "--out");
        string? classData = GetArg(args, "--classdata");
        string? classDataCache = GetArg(args, "--classdata-cache");

        if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(configPath))
            return InvalidUsage("sync-types requires --game <dataDir> and --config <sync-types.json>.");

        SyncConfig cfg = SyncConfig.Load(configPath!);
        SyncRunResult res = GameApiGenerator.Generate(
            game!, cfg, configPath!, outOverride, classData, classDataCache, Console.WriteLine);

        Console.WriteLine($"Generated GameApi at: {res.OutputDirectory}");
        Console.WriteLine($"  Files scanned:   {res.FilesScanned}");
        Console.WriteLine($"  Containers:      {res.ContainersGenerated}");
        Console.WriteLine($"  Handles:         {res.HandlesGenerated} ({res.ResolvedHandles} typed, {res.RawAssetHandles} RawAsset fallback)");
        Console.WriteLine("  " + res.Diff.FormatSummary());
        return 0;
    }

    private static int RunGet(string[] args)
    {
        string? game = GetArg(args, "--game");
        string? file = GetArg(args, "--file");
        string? pathIdText = GetArg(args, "--path-id");
        string? inner = GetArg(args, "--inner");
        string? field = GetArg(args, "--field");
        string? classData = GetArg(args, "--classdata");
        string? classDataCache = GetArg(args, "--classdata-cache");

        if (string.IsNullOrWhiteSpace(game) || string.IsNullOrWhiteSpace(file) || string.IsNullOrWhiteSpace(pathIdText))
            return InvalidUsage("get requires --game <dataDir> --file <relFile> --path-id <id>.");

        if (!long.TryParse(pathIdText, out long pathId))
            return InvalidUsage($"Invalid --path-id '{pathIdText}'.");

        var opts = new PatchOptions
        {
            ClassDataPath = classData,
            ClassDataCacheDirectory = classDataCache
        };

        using var patcher = new AssetPatcher(game!, opts, Console.WriteLine);
        string output = patcher.InspectField(new AssetAddress(file!, pathId, inner), field);
        Console.WriteLine(output);
        return 0;
    }

    private static string? GetArg(string[] args, string flag)
    {
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static int InvalidUsage(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine();
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("AssetBundleModifier.Generator");
        Console.WriteLine("  sync-types --game <Game_Data> --config <sync-types.json> [--out <dir>] [--classdata <tpk>] [--classdata-cache <dir>]");
        Console.WriteLine("  get        --game <Game_Data> --file <relFile> --path-id <id> [--inner <name>] [--field <dotPath>] [--classdata <tpk>]");
    }
}
