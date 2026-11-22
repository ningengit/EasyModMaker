using System.Collections.Concurrent;
using System.Globalization;
using System.Security;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace AssetBundleModifier.Generator;

public sealed record SyncRunResult(
    string OutputDirectory,
    int FilesScanned,
    int ContainersGenerated,
    int HandlesGenerated,
    int ResolvedHandles,
    int RawAssetHandles,
    SyncManifestDiffResult Diff);

public static class GameApiGenerator
{
    public static SyncRunResult Generate(
        string gameDataDirectory,
        SyncConfig config,
        string configFilePath,
        string? outputDirectoryOverride = null,
        string? classDataPath = null,
        string? classDataCacheDir = null,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(gameDataDirectory))
            throw new ArgumentException("Game *_Data directory cannot be empty.", nameof(gameDataDirectory));
        if (config == null) throw new ArgumentNullException(nameof(config));

        string dataDir = Path.GetFullPath(gameDataDirectory);
        if (!Directory.Exists(dataDir))
            throw new DirectoryNotFoundException($"Game data directory not found: {dataDir}");

        string managedDir = Path.Combine(dataDir, "Managed");
        if (!Directory.Exists(managedDir))
            throw new DirectoryNotFoundException($"Managed directory not found: {managedDir}");

        string outDir = string.IsNullOrWhiteSpace(outputDirectoryOverride)
            ? config.ResolveOutputDirectory(configFilePath)
            : Path.GetFullPath(outputDirectoryOverride!);

        var patchOptions = new PatchOptions
        {
            ClassDataPath = classDataPath,
            ClassDataCacheDirectory = classDataCacheDir
        };
        string resolvedTpk = ClassDataResolver.Resolve(patchOptions, log);

        using ManagedTypeIndex typeIndex = ManagedTypeIndex.Load(managedDir, config.PublicizeAssemblies);

        var includeClassSet = new HashSet<string>(config.IncludeClasses, StringComparer.OrdinalIgnoreCase);
        var includeIds = ResolveIncludeClassIds(includeClassSet);

        List<string> configuredFiles = config.Files
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Select(f => f.Trim().Replace('\\', '/').TrimStart('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (configuredFiles.Count == 0)
            throw new InvalidOperationException("sync-types config has no entries in 'files'.");

        var scannedFiles = new ConcurrentBag<ScannedTopFile>();
        var detectedUnityVersions = new ConcurrentBag<string>();
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) };

        Parallel.ForEach(configuredFiles, parallelOptions, relFile =>
        {
            string fullPath = Path.Combine(dataDir, relFile.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Configured game asset file not found: {fullPath}", fullPath);

            var am = new AssetsManager();
            am.LoadClassPackage(resolvedTpk);
            try
            {
                bool isBundle = IsBundleFile(fullPath);
                var innerContainers = new List<ScannedContainer>();

                if (isBundle)
                {
                    BundleFileInstance bun = am.LoadBundleFile(fullPath, unpackIfPacked: true);
                    string bunVer = bun.file.Header.EngineVersion;
                    if (!string.IsNullOrEmpty(bunVer) && bunVer != "0.0.0")
                        detectedUnityVersions.Add(bunVer);

                    var dirs = bun.file.BlockAndDirInfo.DirectoryInfos;
                    var loadedBundleInners = new Dictionary<string, AssetsFileInstance>(StringComparer.OrdinalIgnoreCase);

                    for (int i = 0; i < dirs.Count; i++)
                    {
                        string entryName = dirs[i].Name;
                        if (entryName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) ||
                            entryName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                            continue;

                        AssetsFileInstance? inst;
                        try
                        {
                            inst = am.LoadAssetsFileFromBundle(bun, i, true);
                        }
                        catch
                        {
                            continue;
                        }

                        if (inst == null) continue;
                        EnsureClassDatabaseLoaded(am, inst, detectedUnityVersions);
                        loadedBundleInners[entryName] = inst;
                    }

                    foreach (string entryName in loadedBundleInners.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                    {
                        AssetsFileInstance inst = loadedBundleInners[entryName];
                        List<ScannedAssetInfo> assets = ScanAssetsFile(
                            am, dataDir, inst, entryName, loadedBundleInners, includeIds, typeIndex);
                        innerContainers.Add(new ScannedContainer(relFile, entryName, assets));
                    }
                }
                else
                {
                    AssetsFileInstance inst = am.LoadAssetsFile(fullPath, true);
                    EnsureClassDatabaseLoaded(am, inst, detectedUnityVersions);
                    List<ScannedAssetInfo> assets = ScanAssetsFile(
                        am, dataDir, inst, null, null, includeIds, typeIndex);
                    innerContainers.Add(new ScannedContainer(relFile, null, assets));
                }

                scannedFiles.Add(new ScannedTopFile(relFile, isBundle, innerContainers));
            }
            finally
            {
                try { am.UnloadAllAssetsFiles(true); } catch { }
                try { am.UnloadAllBundleFiles(); } catch { }
            }
        });

        // Deterministic file ordering and collision-free top-level class names
        List<ScannedTopFile> orderedFiles = scannedFiles
            .OrderBy(f => f.RelFile, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Dictionary<string, string> fileClassNames = AssignTopFileClassNames(orderedFiles);

        Directory.CreateDirectory(outDir);

        string manifestPath = Path.Combine(outDir, "sync-types.manifest.json");
        SyncManifest? previousManifest = SyncManifest.TryLoad(manifestPath);

        string unityVersion = detectedUnityVersions
            .FirstOrDefault(v => !string.IsNullOrEmpty(v) && v != "0.0.0") ?? "Unknown";

        var manifest = new SyncManifest
        {
            SchemaVersion = SyncManifest.CurrentSchemaVersion,
            GameName = config.GameName,
            Namespace = config.Namespace,
            UnityVersion = unityVersion
        };

        var expectedCsFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int containersGenerated = 0;

        foreach (ScannedTopFile file in orderedFiles)
        {
            string fileClass = fileClassNames[file.RelFile];
            string csFileName = fileClass + ".g.cs";
            expectedCsFiles.Add(csFileName);

            string sourceText = EmitFileCode(
                config.Namespace,
                fileClass,
                file,
                manifest.Handles,
                ref containersGenerated);

            File.WriteAllText(Path.Combine(outDir, csFileName), sourceText, Encoding.UTF8);
        }

        // Remove stale generated *.g.cs files from prior runs
        foreach (string existingCs in Directory.GetFiles(outDir, "*.g.cs"))
        {
            if (!expectedCsFiles.Contains(Path.GetFileName(existingCs)))
                File.Delete(existingCs);
        }

        // Emit <GameName>.GameApi.csproj and GameApi.props
        string csprojName = config.GameName + ".GameApi.csproj";
        File.WriteAllText(
            Path.Combine(outDir, "GameApi.props"),
            BuildGameApiPropsText(managedDir, config),
            Encoding.UTF8);
        File.WriteAllText(
            Path.Combine(outDir, csprojName),
            BuildGameApiCsprojText(config),
            Encoding.UTF8);

        manifest.Handles.Sort((a, b) =>
        {
            int c = string.Compare(a.File, b.File, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = string.Compare(a.Inner ?? "", b.Inner ?? "", StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            return a.PathId.CompareTo(b.PathId);
        });

        SyncManifestDiffResult diff = SyncManifestDiffResult.Compute(previousManifest, manifest);
        File.WriteAllText(manifestPath, SyncManifest.Serialize(manifest), Encoding.UTF8);

        int resolvedCount = manifest.Handles.Count(h => h.Resolved);
        int rawCount = manifest.Handles.Count - resolvedCount;

        return new SyncRunResult(
            outDir,
            orderedFiles.Count,
            containersGenerated,
            manifest.Handles.Count,
            resolvedCount,
            rawCount,
            diff);
    }

    public static string BuildGameApiPropsText(string defaultManagedDirectory, SyncConfig config)
    {
        string escapedDefaultManaged = SecurityElement.Escape(Path.GetFullPath(defaultManagedDirectory)) ?? "";
        var sb = new StringBuilder();
        sb.AppendLine("<Project>");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <_AbmGameManaged>$(GameManaged)</_AbmGameManaged>");
        sb.AppendLine("    <_AbmGameManaged Condition=\"'$(_AbmGameManaged)' == ''\">$(GameManagedDir)</_AbmGameManaged>");
        sb.AppendLine("    <_AbmGameManaged Condition=\"'$(_AbmGameManaged)' == ''\">$(GAME_MANAGED_DIR)</_AbmGameManaged>");
        if (!string.IsNullOrEmpty(escapedDefaultManaged))
            sb.AppendLine($"    <_AbmGameManaged Condition=\"'$(_AbmGameManaged)' == '' and Exists('{escapedDefaultManaged}')\">{escapedDefaultManaged}</_AbmGameManaged>");
        sb.AppendLine("    <_AbmHasGameManaged>false</_AbmHasGameManaged>");
        sb.AppendLine("    <_AbmHasGameManaged Condition=\"'$(_AbmGameManaged)' != '' and (Exists('$(_AbmGameManaged)\\UnityEngine.CoreModule.dll') or Exists('$(_AbmGameManaged)\\UnityEngine.dll'))\">true</_AbmHasGameManaged>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine();
        sb.AppendLine("  <Target Name=\"_AbmValidateGameApiTfm\" BeforeTargets=\"BeforeBuild\">");
        sb.AppendLine("    <Error Condition=\"'$(TargetFrameworkIdentifier)' == '.NETFramework' or '$(TargetFramework)' == 'netstandard2.0'\"");
        sb.AppendLine("           Text=\"Generated GameApi and Unity mod assemblies cannot target .NET Framework or netstandard2.0 because Unity game assemblies target netstandard2.0/2.1 or net4x. Target net10.0/net11.0 (installer) or netstandard2.1 (in-game hooks).\" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine();
        sb.AppendLine("  <Target Name=\"_AbmValidateGameManaged\" BeforeTargets=\"BeforeBuild\">");
        sb.AppendLine("    <Error Condition=\"'$(_AbmHasGameManaged)' != 'true'\"");
        sb.AppendLine("           Text=\"Game Managed directory not found ('$(_AbmGameManaged)'). Run AssetBundleModifier.Generator sync-types, pass -p:GameManaged=&quot;&lt;path-to-Game_Data/Managed&gt;&quot;, or set GAME_MANAGED_DIR.\" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine();
        sb.AppendLine("  <ItemGroup Condition=\"'$(_AbmHasGameManaged)' == 'true'\">");
        sb.AppendLine("    <_AbmGameDll Include=\"$(_AbmGameManaged)\\*.dll\"");
        sb.AppendLine("                 Exclude=\"$(_AbmGameManaged)\\System*.dll;$(_AbmGameManaged)\\mscorlib.dll;$(_AbmGameManaged)\\netstandard.dll;$(_AbmGameManaged)\\Mono.*.dll;$(_AbmGameManaged)\\Microsoft.*.dll;$(_AbmGameManaged)\\PlainAndEasyInjector*.dll;$(_AbmGameManaged)\\AssetBundleModifier*.dll;$(_AbmGameManaged)\\$(AssemblyName)*.dll\" />");
        sb.AppendLine("    <Reference Include=\"@(_AbmGameDll)\" Private=\"false\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine();

        List<string> pubList = (config.PublicizeAssemblies ?? new List<string>())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Where(a => !IsForbiddenPublicizeAssembly(a))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pubList.Count > 0)
        {
            sb.AppendLine("  <ItemGroup Condition=\"'$(_AbmHasGameManaged)' == 'true'\">");
            sb.AppendLine("    <PackageReference Include=\"Krafs.Publicizer\" Version=\"2.3.2\" PrivateAssets=\"all\" Condition=\"'$(ManagePackageVersionsCentrally)' != 'true'\" />");
            sb.AppendLine("    <PackageReference Include=\"Krafs.Publicizer\" PrivateAssets=\"all\" Condition=\"'$(ManagePackageVersionsCentrally)' == 'true'\" />");
            foreach (string asm in pubList)
            {
                string escapedAsm = SecurityElement.Escape(asm) ?? "";
                sb.AppendLine($"    <Publicize Include=\"{escapedAsm}\" Condition=\"Exists('$(_AbmGameManaged)\\{escapedAsm}.dll')\" />");
            }
            sb.AppendLine("  </ItemGroup>");
        }

        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    public static string BuildGameApiCsprojText(SyncConfig config)
    {
        string fwVer = SecurityElement.Escape(string.IsNullOrWhiteSpace(config.FrameworkVersion) ? "0.1.0-dev" : config.FrameworkVersion) ?? "0.1.0-dev";
        string ns = SecurityElement.Escape(config.Namespace) ?? "GameMod.GameAssets";
        var sb = new StringBuilder();
        sb.AppendLine("<Project Sdk=\"Microsoft.NET.Sdk\">");
        sb.AppendLine("  <PropertyGroup>");
        sb.AppendLine("    <TargetFramework>netstandard2.1</TargetFramework>");
        sb.AppendLine("    <ImplicitUsings>enable</ImplicitUsings>");
        sb.AppendLine("    <Nullable>enable</Nullable>");
        sb.AppendLine("    <LangVersion>latest</LangVersion>");
        sb.AppendLine($"    <RootNamespace>{ns}</RootNamespace>");
        sb.AppendLine("    <IsPackable>false</IsPackable>");
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine();
        sb.AppendLine("  <Import Project=\"GameApi.props\" />");
        sb.AppendLine();
        sb.AppendLine("  <ItemGroup Condition=\"'$(UseLocalFramework)' == 'true'\">");
        sb.AppendLine("    <ProjectReference Include=\"$(LocalFrameworkDir)\\src\\AssetBundleModifier\\AssetBundleModifier.csproj\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("  <ItemGroup Condition=\"'$(UseLocalFramework)' != 'true'\">");
        sb.AppendLine($"    <PackageReference Include=\"AssetBundleModifier\" Version=\"{fwVer}\" Condition=\"'$(ManagePackageVersionsCentrally)' != 'true'\" />");
        sb.AppendLine("    <PackageReference Include=\"AssetBundleModifier\" Condition=\"'$(ManagePackageVersionsCentrally)' == 'true'\" />");
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }

    private static bool IsForbiddenPublicizeAssembly(string asmName)
        => asmName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
           || asmName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
           || asmName.StartsWith("System", StringComparison.OrdinalIgnoreCase)
           || asmName.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase)
           || asmName.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> AssignTopFileClassNames(List<ScannedTopFile> files)
    {
        var initial = files.ToDictionary(
            f => f.RelFile,
            f => IdentifierNaming.FileToClassName(f.RelFile, includeParentDir: false),
            StringComparer.OrdinalIgnoreCase);

        var dupNames = initial.Values
            .GroupBy(v => v, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (ScannedTopFile f in files)
        {
            string baseName = initial[f.RelFile];
            string cand = dupNames.Contains(baseName)
                ? IdentifierNaming.FileToClassName(f.RelFile, includeParentDir: true)
                : baseName;

            string final = cand;
            int n = 2;
            while (!used.Add(final))
            {
                final = $"{cand}_{n++}";
            }
            result[f.RelFile] = final;
        }
        return result;
    }

    private static string EmitFileCode(
        string rootNamespace,
        string fileClassName,
        ScannedTopFile topFile,
        List<SyncManifestHandle> manifestHandles,
        ref int containerCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine($"namespace {rootNamespace};");
        sb.AppendLine();
        sb.AppendLine($"public static class {fileClassName}");
        sb.AppendLine("{");

        if (!topFile.IsBundle || topFile.Containers.Count <= 1)
        {
            ScannedContainer c = topFile.Containers[0];
            EmitContainerMembers(sb, "    ", fileClassName, c, manifestHandles);
            containerCount++;
        }
        else
        {
            var usedInnerNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (ScannedContainer c in topFile.Containers)
            {
                string innerBase = IdentifierNaming.InnerToClassName(c.Inner ?? "Inner");
                if (string.Equals(innerBase, fileClassName, StringComparison.Ordinal))
                    innerBase += "_Inner";

                string innerClass = innerBase;
                int n = 2;
                while (!usedInnerNames.Add(innerClass))
                    innerClass = $"{innerBase}_{n++}";

                sb.AppendLine($"    public static class {innerClass}");
                sb.AppendLine("    {");
                EmitContainerMembers(sb, "        ", $"{fileClassName}.{innerClass}", c, manifestHandles, innerClass);
                sb.AppendLine("    }");
                sb.AppendLine();
                containerCount++;
            }
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitContainerMembers(
        StringBuilder sb,
        string indent,
        string qualifiedClassPrefix,
        ScannedContainer container,
        List<SyncManifestHandle> manifestHandles,
        string? directEnclosingClass = null)
    {
        string enclosing = directEnclosingClass ?? qualifiedClassPrefix;
        string fileLit = EscapeCSharpString(container.File);
        string innerExpr = container.Inner == null ? "null" : EscapeCSharpString(container.Inner);

        sb.AppendLine($"{indent}public static readonly global::AssetBundleModifier.AssetContainer Container = new({fileLit}, {innerExpr});");

        List<(ScannedAssetInfo Asset, string Symbol, string DisplayName)> named =
            IdentifierNaming.AssignHandleNames(container.Assets, enclosing);

        if (named.Count > 0)
            sb.AppendLine();

        foreach (var (asset, symbol, displayName) in named)
        {
            string expectedTypeExpr = asset.ManagedType.ExpectedTypeName == null
                ? "null"
                : EscapeCSharpString(asset.ManagedType.ExpectedTypeName);
            string expectedNameExpr = string.IsNullOrEmpty(asset.AssetName)
                ? "null"
                : EscapeCSharpString(asset.AssetName);
            string displayLit = EscapeCSharpString(displayName);

            sb.AppendLine(
                $"{indent}public static readonly global::AssetBundleModifier.Handle<{asset.ManagedType.CSharpType}> {symbol} = " +
                $"new({fileLit}, {asset.PathId.ToString(CultureInfo.InvariantCulture)}L, {innerExpr}, {expectedTypeExpr}, {expectedNameExpr}, {displayLit});");

            manifestHandles.Add(new SyncManifestHandle
            {
                Symbol = $"{qualifiedClassPrefix}.{symbol}",
                File = container.File,
                Inner = container.Inner,
                PathId = asset.PathId,
                ClassName = asset.ClassName,
                CSharpType = asset.ManagedType.CSharpType,
                ExpectedTypeName = asset.ManagedType.ExpectedTypeName,
                AssetName = asset.AssetName,
                DisplayName = displayName,
                Resolved = asset.ManagedType.Resolved
            });
        }
    }

    private static List<ScannedAssetInfo> ScanAssetsFile(
        AssetsManager am,
        string dataDir,
        AssetsFileInstance inst,
        string? innerName,
        Dictionary<string, AssetsFileInstance>? bundleInners,
        HashSet<int> includeClassIds,
        ManagedTypeIndex typeIndex)
    {
        var results = new List<ScannedAssetInfo>();
        Dictionary<long, string>? goNames = null;
        var externalFileCache = new Dictionary<string, AssetsFileInstance?>(StringComparer.OrdinalIgnoreCase);

        foreach (AssetFileInfo info in inst.file.AssetInfos)
        {
            if (!includeClassIds.Contains(info.TypeId))
                continue;

            AssetReadFlags readFlags = info.TypeId == (int)AssetClassID.MonoBehaviour
                ? AssetReadFlags.SkipMonoBehaviourFields
                : AssetReadFlags.None;

            AssetTypeValueField? bf = null;
            try
            {
                bf = am.GetBaseField(inst, info, readFlags);
            }
            catch
            {
                try { bf = am.GetBaseField(inst, info); }
                catch { bf = null; }
            }

            if (bf == null || bf.IsDummy)
                continue;

            string assetName = bf["m_Name"].IsDummy ? "" : (bf["m_Name"].AsString ?? "");
            string parentGoName = "";
            if (string.IsNullOrWhiteSpace(assetName))
            {
                AssetTypeValueField goPtr = bf["m_GameObject"];
                if (!goPtr.IsDummy)
                {
                    int goFileId = goPtr["m_FileID"].IsDummy ? 0 : goPtr["m_FileID"].AsInt;
                    long goPathId = goPtr["m_PathID"].IsDummy ? 0L : goPtr["m_PathID"].AsLong;
                    if (goFileId == 0 && goPathId != 0)
                    {
                        goNames ??= BuildGameObjectNameCache(am, inst);
                        goNames.TryGetValue(goPathId, out parentGoName!);
                        parentGoName ??= "";
                    }
                }
            }

            string unityClassName = GetUnityClassName(am, info.TypeId);
            ResolvedManagedType resolvedType;

            if (info.TypeId == (int)AssetClassID.MonoBehaviour)
            {
                AssetTypeValueField scriptPtr = bf["m_Script"];
                int extFileId = scriptPtr.IsDummy || scriptPtr["m_FileID"].IsDummy ? 0 : scriptPtr["m_FileID"].AsInt;
                long extPathId = scriptPtr.IsDummy || scriptPtr["m_PathID"].IsDummy ? 0L : scriptPtr["m_PathID"].AsLong;

                AssetTypeValueField? msField = ResolveMonoScriptField(
                    am, dataDir, inst, bundleInners, externalFileCache, extFileId, extPathId);

                if (msField != null && !msField.IsDummy)
                {
                    string asmName = msField["m_AssemblyName"].IsDummy ? "" : (msField["m_AssemblyName"].AsString ?? "");
                    string ns = msField["m_Namespace"].IsDummy ? "" : (msField["m_Namespace"].AsString ?? "");
                    string cls = msField["m_ClassName"].IsDummy ? "" : (msField["m_ClassName"].AsString ?? "");
                    resolvedType = typeIndex.ResolveMonoScript(asmName, ns, cls);
                }
                else
                {
                    resolvedType = new ResolvedManagedType(ManagedTypeIndex.RawAssetCSharpType, "RawAsset", null, Resolved: false);
                }
            }
            else
            {
                resolvedType = typeIndex.ResolveNativeUnityClass(unityClassName);
            }

            results.Add(new ScannedAssetInfo(
                info.PathId,
                unityClassName,
                assetName,
                parentGoName,
                resolvedType));
        }

        return results;
    }

    private static Dictionary<long, string> BuildGameObjectNameCache(AssetsManager am, AssetsFileInstance inst)
    {
        var map = new Dictionary<long, string>();
        foreach (AssetFileInfo goInfo in inst.file.GetAssetsOfType(AssetClassID.GameObject))
        {
            try
            {
                AssetTypeValueField goField = am.GetBaseField(inst, goInfo);
                string name = goField["m_Name"].IsDummy ? "" : (goField["m_Name"].AsString ?? "");
                if (!string.IsNullOrWhiteSpace(name))
                    map[goInfo.PathId] = name;
            }
            catch
            {
                // Ignore unreadable GameObject cleanly.
            }
        }
        return map;
    }

    private static AssetTypeValueField? ResolveMonoScriptField(
        AssetsManager am,
        string dataDir,
        AssetsFileInstance inst,
        Dictionary<string, AssetsFileInstance>? bundleInners,
        Dictionary<string, AssetsFileInstance?> externalFileCache,
        int extFileId,
        long extPathId)
    {
        if (extPathId == 0)
            return null;

        if (extFileId == 0)
        {
            AssetFileInfo? localInfo = inst.file.GetAssetInfo(extPathId);
            return localInfo == null ? null : am.GetBaseField(inst, localInfo);
        }

        if (extFileId > 0 && extFileId <= inst.file.Metadata.Externals.Count)
        {
            string extRaw = inst.file.Metadata.Externals[extFileId - 1].PathName.Replace('\\', '/');
            string extName = Path.GetFileName(extRaw);

            if (bundleInners != null && !string.IsNullOrEmpty(extName))
            {
                if (bundleInners.TryGetValue(extName, out AssetsFileInstance? sibling))
                {
                    AssetFileInfo? sibInfo = sibling.file.GetAssetInfo(extPathId);
                    if (sibInfo != null)
                        return am.GetBaseField(sibling, sibInfo);
                }
            }

            try
            {
                AssetExternal ext = am.GetExtAsset(inst, extFileId, extPathId, onlyGetInfo: false);
                if (ext.baseField != null && !ext.baseField.IsDummy)
                    return ext.baseField;
            }
            catch
            {
                // Fall back to DataDirectory lookup.
            }

            if (!string.IsNullOrEmpty(extName))
            {
                if (!externalFileCache.TryGetValue(extName, out AssetsFileInstance? depInst))
                {
                    depInst = TryLoadExternalAssetsFile(am, dataDir, extName);
                    externalFileCache[extName] = depInst;
                }

                if (depInst != null)
                {
                    AssetFileInfo? msInfo = depInst.file.GetAssetInfo(extPathId);
                    if (msInfo != null)
                        return am.GetBaseField(depInst, msInfo);
                }
            }
        }

        return null;
    }

    private static AssetsFileInstance? TryLoadExternalAssetsFile(AssetsManager am, string dataDir, string fileName)
    {
        foreach (string candidate in new[]
                 {
                     Path.Combine(dataDir, fileName),
                     Path.Combine(dataDir, "Resources", fileName)
                 })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                AssetsFileInstance? existing = am.Files.FirstOrDefault(f =>
                    string.Equals(f.path, candidate, StringComparison.OrdinalIgnoreCase));
                return existing ?? am.LoadAssetsFile(candidate, true);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static HashSet<int> ResolveIncludeClassIds(HashSet<string> includeClassNames)
    {
        var ids = new HashSet<int>();
        foreach (string name in includeClassNames)
        {
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric))
            {
                ids.Add(numeric);
                continue;
            }

            if (Enum.TryParse<AssetClassID>(name, ignoreCase: true, out AssetClassID parsed))
                ids.Add((int)parsed);
            else
                throw new ArgumentException($"Unknown Unity AssetClassID '{name}' in includeClasses.");
        }
        return ids;
    }

    private static string GetUnityClassName(AssetsManager am, int typeId)
    {
        if (Enum.IsDefined(typeof(AssetClassID), typeId))
            return ((AssetClassID)typeId).ToString();

        ClassDatabaseType? cldbType = am.ClassDatabase?.FindAssetClassByID(typeId);
        return cldbType != null ? am.ClassDatabase!.GetString(cldbType.Name) : $"Class_{typeId}";
    }

    private static void EnsureClassDatabaseLoaded(AssetsManager am, AssetsFileInstance inst, ConcurrentBag<string> versions)
    {
        string version = inst.file.Metadata.UnityVersion;
        if (version == "0.0.0" && inst.parentBundle != null)
            version = inst.parentBundle.file.Header.EngineVersion;
        if (string.IsNullOrEmpty(version) || version == "0.0.0")
            return;

        versions.Add(version);
        if (am.ClassDatabase == null)
        {
            try { am.LoadClassDatabaseFromPackage(version); }
            catch { /* bundle has embedded TypeTree */ }
        }
    }

    private static bool IsBundleFile(string path)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] buf = new byte[8];
        int read = fs.Read(buf, 0, buf.Length);
        if (read < 7) return false;
        string header = Encoding.ASCII.GetString(buf, 0, read);
        return header.StartsWith("UnityFS", StringComparison.Ordinal) ||
               header.StartsWith("UnityRaw", StringComparison.Ordinal) ||
               header.StartsWith("UnityWeb", StringComparison.Ordinal);
    }

    private static string EscapeCSharpString(string s)
    {
        var sb = new StringBuilder(s.Length + 4);
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                case '\0': sb.Append("\\0"); break;
                default:
                    if (char.IsControl(c))
                        sb.Append($"\\u{(int)c:x4}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private sealed record ScannedContainer(string File, string? Inner, List<ScannedAssetInfo> Assets);
    private sealed record ScannedTopFile(string RelFile, bool IsBundle, List<ScannedContainer> Containers);
}
