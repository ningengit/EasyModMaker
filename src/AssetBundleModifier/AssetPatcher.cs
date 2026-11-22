using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using AssetsTools.NET;
using AssetsTools.NET.Extra;

namespace AssetBundleModifier;

public sealed record PatchResult(
    bool Success,
    int FilesModified,
    int OperationsApplied,
    IReadOnlyList<string> Errors,
    IReadOnlyList<AddedAssetRecord> AddedAssets);

/// <summary>
/// Executes a <see cref="ModPlan"/> against a Unity game's <c>*_Data</c> directory with atomic up-front
/// verification, parallel container processing, pristine backups, and <see cref="AddedAssetsManifest"/> emission.
/// </summary>
public sealed class AssetPatcher : IDisposable
{
    private readonly PatchOptions options;
    private readonly BackupStore backups;
    private readonly Action<string>? log;
    private readonly Lazy<string> classDataPath;

    public string DataDirectory { get; }
    public PatchOptions Options => options;

    public AssetPatcher(string dataDirectory, PatchOptions? options = null, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("Data directory cannot be empty.", nameof(dataDirectory));

        DataDirectory = Path.GetFullPath(dataDirectory);
        this.options = options ?? new PatchOptions();
        this.log = log;
        backups = new BackupStore(DataDirectory, this.options.BackupDirectoryName, log);
        classDataPath = new Lazy<string>(
            () => ClassDataResolver.Resolve(this.options, this.log),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public void Dispose()
    {
        // Managers are short-lived and disposed per verification/apply worker.
    }

    public IReadOnlyList<string> Verify(ModPlan plan)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));

        List<IPatchOp> ops = plan.Operations.Where(o => o != null).ToList();
        if (ops.Count == 0) return Array.Empty<string>();

        string resolvedTpk = classDataPath.Value;
        var errors = new ConcurrentBag<string>();
        var groups = ops.GroupBy(o => o.Target.File, StringComparer.OrdinalIgnoreCase).ToList();

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) };
        Parallel.ForEach(groups, parallelOptions, group =>
        {
            string fullPath = PathUtil.Combine(DataDirectory, group.Key);
            if (!File.Exists(fullPath))
            {
                errors.Add($"{group.Key}: file not found at {fullPath}");
                return;
            }

            string readPath = backups.GetOriginalReadPath(fullPath);
            AssetsManager am = CreateManager(resolvedTpk);
            try
            {
                bool hasBundleOps = group.Any(o => o.Target.Inner != null);
                var container = new ContainerSession(
                    am, DataDirectory, readPath, fullPath, group.Key, hasBundleOps,
                    backups, options, null, log);

                foreach (IPatchOp op in group)
                {
                    try
                    {
                        var ctx = new PatchVerifyContext(op.Target, container);
                        op.Verify(ctx);
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{op.Description}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{group.Key}: {ex.Message}");
            }
            finally
            {
                UnloadManager(am);
            }
        });

        return errors.OrderBy(e => e, StringComparer.Ordinal).ToList();
    }

    public PatchResult Apply(ModPlan plan)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));

        List<IPatchOp> ops = plan.Operations.Where(o => o != null).ToList();
        if (ops.Count == 0)
            return new PatchResult(true, 0, 0, Array.Empty<string>(), Array.Empty<AddedAssetRecord>());

        // Phase 1: Atomic up-front verification BEFORE touching any game files or backups on disk.
        IReadOnlyList<string> verifyErrors = Verify(plan);
        if (verifyErrors.Count > 0)
        {
            return new PatchResult(
                Success: false,
                FilesModified: 0,
                OperationsApplied: 0,
                Errors: verifyErrors,
                AddedAssets: Array.Empty<AddedAssetRecord>());
        }

        string resolvedTpk = classDataPath.Value;
        long FileSizeSafe(string rel)
        {
            try
            {
                string p = PathUtil.Combine(DataDirectory, rel);
                return File.Exists(p) ? new FileInfo(p).Length : 0L;
            }
            catch { return 0L; }
        }

        var groups = ops
            .GroupBy(o => o.Target.File, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => FileSizeSafe(g.Key))
            .ToList();

        var applyErrors = new ConcurrentBag<string>();
        var addedBag = new ConcurrentBag<AddedAssetRecord>();
        var succeededFiles = new ConcurrentBag<string>();
        int opsApplied = 0;

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) };
        Parallel.ForEach(groups, parallelOptions, group =>
        {
            var fileLines = new List<string> { group.Key };
            Action<string> bufferedLog = line => fileLines.Add(line);
            string fullPath = PathUtil.Combine(DataDirectory, group.Key);
            var touchedFinalOutputs = new List<string>();
            AssetsManager am = CreateManager(resolvedTpk);
            ContainerSession? session = null;
            List<(string Temp, string Final)> outputs;

            try
            {
                string readPath = backups.GetOriginalReadPath(fullPath);
                bool hasBundleOps = group.Any(o => o.Target.Inner != null);
                session = new ContainerSession(
                    am, DataDirectory, readPath, fullPath, group.Key, hasBundleOps,
                    backups, options, addedBag, bufferedLog);

                foreach (IPatchOp op in group)
                {
                    try
                    {
                        op.Apply(new PatchApplyContext(op.Target, session));
                        Interlocked.Increment(ref opsApplied);
                        bufferedLog($"  ok  {op.Description}");
                    }
                    catch (Exception ex)
                    {
                        throw new ModPatchException($"{op.Description}: {ex.Message}", ex);
                    }
                }

                outputs = session.WriteTemporaryFiles();
            }
            catch (Exception ex)
            {
                applyErrors.Add($"{group.Key}: {ex.Message}");
                bufferedLog($"  FAILED: {ex.Message}");
                FlushLog(fileLines);
                return;
            }
            finally
            {
                UnloadManager(am);
            }

            try
            {
                foreach ((string temp, string final) in outputs)
                {
                    backups.PreserveOriginalBeforeReplace(final);
                    touchedFinalOutputs.Add(final);
                    if (File.Exists(final)) File.Delete(final);
                    File.Move(temp, final);
                    backups.RecordPatched(final);
                }
                succeededFiles.Add(group.Key);
            }
            catch (Exception ex)
            {
                applyErrors.Add($"{group.Key}: {ex.Message}");
                foreach (string f in touchedFinalOutputs)
                {
                    try { backups.RestoreBackupOnFailure(f); } catch { }
                }
                bufferedLog($"  FAILED during file commit: {ex.Message}");
            }
            finally
            {
                if (session != null)
                {
                    foreach (string t in session.TempFiles)
                    {
                        if (File.Exists(t))
                        {
                            try { File.Delete(t); } catch { }
                        }
                    }
                }
                FlushLog(fileLines);
            }
        });

        backups.Save();
        List<AddedAssetRecord> addedList = addedBag
            .OrderBy(a => a.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Inner ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.PathId)
            .ToList();
        UpdateAddedAssetsManifest(succeededFiles, addedList);

        List<string> finalErrors = applyErrors.OrderBy(e => e, StringComparer.Ordinal).ToList();
        return new PatchResult(
            Success: finalErrors.Count == 0,
            FilesModified: succeededFiles.Count,
            OperationsApplied: opsApplied,
            Errors: finalErrors,
            AddedAssets: addedList);
    }

    public int Revert()
    {
        int restored = backups.Revert();
        string manifestPath = ManifestFullPath;
        if (File.Exists(manifestPath))
            File.Delete(manifestPath);

        string addedDir = Path.Combine(Path.GetDirectoryName(manifestPath) ?? DataDirectory, "AddedAssets");
        if (Directory.Exists(addedDir))
            Directory.Delete(addedDir, recursive: true);

        return restored;
    }

    public string InspectField(AssetAddress address, string? dotPath = null)
    {
        string resolvedTpk = classDataPath.Value;
        string fullPath = PathUtil.Combine(DataDirectory, address.File);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Game asset file not found: {fullPath}", fullPath);

        AssetsManager am = CreateManager(resolvedTpk);
        try
        {
            var container = new ContainerSession(
                am, DataDirectory, fullPath, fullPath, address.File, address.Inner != null,
                backups, options, null, log);
            AssetTypeValueField root = container.GetRootField(address);
            AssetTypeValueField f = string.IsNullOrEmpty(dotPath) ? root : FieldPath.Navigate(root, dotPath!);
            return DescribeField(f);
        }
        finally
        {
            UnloadManager(am);
        }
    }

    private string ManifestFullPath => PathUtil.Combine(DataDirectory, options.AddedAssetsManifestRelativePath);

    private void UpdateAddedAssetsManifest(IEnumerable<string> succeededFiles, IReadOnlyList<AddedAssetRecord> newEntries)
    {
        var updatedFiles = new HashSet<string>(succeededFiles, StringComparer.OrdinalIgnoreCase);
        var merged = new List<AddedAssetRecord>();

        string manifestPath = ManifestFullPath;
        if (File.Exists(manifestPath))
        {
            try
            {
                AddedAssetsManifest existing = AddedAssetsManifest.Deserialize(File.ReadAllText(manifestPath, Encoding.UTF8));
                foreach (AddedAssetRecord e in existing.Assets)
                {
                    if (!updatedFiles.Contains(e.File))
                        merged.Add(e);
                }
            }
            catch
            {
                // Replace unreadable manifest cleanly.
            }
        }

        merged.AddRange(newEntries);
        List<AddedAssetRecord> sorted = merged
            .OrderBy(e => e.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Inner ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.PathId)
            .ToList();

        if (sorted.Count > 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
            var manifest = new AddedAssetsManifest
            {
                SchemaVersion = AddedAssetsManifest.CurrentSchemaVersion,
                Assets = sorted
            };
            File.WriteAllText(manifestPath, AddedAssetsManifest.Serialize(manifest), Encoding.UTF8);
        }
        else if (File.Exists(manifestPath))
        {
            File.Delete(manifestPath);
        }
    }

    private AssetsManager CreateManager(string resolvedClassDataPath)
    {
        var am = new AssetsManager();
        am.LoadClassPackage(resolvedClassDataPath);

        string managed = Path.Combine(DataDirectory, "Managed");
        if (Directory.Exists(managed))
            am.MonoTempGenerator = new MonoCecilTempGenerator(managed);

        return am;
    }

    private static void UnloadManager(AssetsManager am)
    {
        try { am.UnloadAllAssetsFiles(true); } catch { }
        try { am.UnloadAllBundleFiles(); } catch { }
    }

    private void FlushLog(List<string> lines)
    {
        if (log == null) return;
        lock (log)
        {
            foreach (string line in lines) log(line);
        }
    }

    private static string DescribeField(AssetTypeValueField f)
    {
        string type = f.TemplateField.Type;
        switch (type)
        {
            case "string": return $"string \"{f.AsString}\"";
            case "bool": return $"bool {f.AsBool}";
            case "int":
            case "SInt32": return $"{type} {f.AsInt}";
            case "unsigned int": return $"{type} {f.AsUInt}";
            case "float": return $"float {f.AsFloat.ToString(CultureInfo.InvariantCulture)}";
            case "double": return $"double {f.AsDouble.ToString(CultureInfo.InvariantCulture)}";
            case "UInt64":
            case "FileSize": return $"{type} {f.AsULong}";
            case "SInt64": return $"{type} {f.AsLong}";
            default:
                if (f.Children.Count == 0) return type;
                return $"{type} with {f.Children.Count} children: " +
                       string.Join(", ", f.Children.Take(30).Select(c => c.TemplateField.Name));
        }
    }

    private sealed class ContainerSession : IPatchHost
    {
        private sealed class InnerSession
        {
            public required string Name { get; init; }
            public required AssetsFileInstance Inst { get; init; }
            public Dictionary<long, AssetTypeValueField> Fields { get; } = new();
            public HashSet<long> Dirty { get; } = new();
        }

        private static readonly byte[] ZeroChunk = new byte[65536];

        private readonly AssetsManager am;
        private readonly string dataDir;
        private readonly string filePath;
        private readonly string relGameFile;
        private readonly BackupStore backups;
        private readonly PatchOptions options;
        private readonly ConcurrentBag<AddedAssetRecord>? addedBag;
        private readonly Action<string>? log;
        private readonly BundleFileInstance? bundle;
        private readonly Dictionary<string, InnerSession> sessions = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]> resources = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, MemoryStream> resourceStreams = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> modifiedResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> claimedRanges = new(StringComparer.OrdinalIgnoreCase);

        public List<string> TempFiles { get; } = new();

        public string DataDirectory => dataDir;
        public PatchOptions Options => options;

        public ContainerSession(
            AssetsManager am,
            string dataDir,
            string readPath,
            string writePath,
            string relGameFile,
            bool isBundle,
            BackupStore backups,
            PatchOptions options,
            ConcurrentBag<AddedAssetRecord>? addedBag,
            Action<string>? log)
        {
            this.am = am;
            this.dataDir = dataDir;
            filePath = writePath;
            this.relGameFile = relGameFile.Replace('\\', '/');
            this.backups = backups;
            this.options = options;
            this.addedBag = addedBag;
            this.log = log;

            if (isBundle)
                bundle = am.LoadBundleFile(readPath, true);
        }

        public void Log(string message) => log?.Invoke(message);

        public string ResolveLocalFile(string relativeOrAbsolutePath)
            => PathUtil.ResolveLocal(options.ModBaseDirectory, relativeOrAbsolutePath);

        public AssetTypeValueField GetRootField(AssetAddress address)
        {
            InnerSession s = GetSession(address.Inner);
            return GetField(s, address.PathId);
        }

        public bool AssetExists(AssetAddress address)
        {
            if (!string.Equals(address.File, relGameFile, StringComparison.OrdinalIgnoreCase))
                return false;

            InnerSession s = GetSession(address.Inner);
            return s.Inst.file.GetAssetInfo(address.PathId) != null;
        }

        public int? TryGetAssetClassId(AssetAddress address)
        {
            InnerSession s = GetSession(address.Inner);
            AssetFileInfo? info = s.Inst.file.GetAssetInfo(address.PathId);
            return info?.TypeId;
        }

        public string? TryGetAssetTypeName(AssetAddress address)
        {
            InnerSession s = GetSession(address.Inner);
            AssetFileInfo? info = s.Inst.file.GetAssetInfo(address.PathId);
            if (info == null) return null;

            if (info.TypeId == (int)AssetClassID.MonoBehaviour)
            {
                AssetTypeValueField mb = GetField(s, address.PathId);
                AssetTypeValueField scriptPtr = mb["m_Script"];
                if (!scriptPtr.IsDummy)
                {
                    int extFileId = scriptPtr["m_FileID"].IsDummy ? 0 : scriptPtr["m_FileID"].AsInt;
                    long extPathId = scriptPtr["m_PathID"].IsDummy ? 0L : scriptPtr["m_PathID"].AsLong;
                    if (extPathId != 0)
                    {
                        AssetTypeValueField? scriptField = TryReadMonoScriptField(s, scriptPtr, extFileId, extPathId);
                        if (scriptField != null && !scriptField.IsDummy)
                        {
                            string ns = scriptField["m_Namespace"].IsDummy ? "" : scriptField["m_Namespace"].AsString;
                            string cls = scriptField["m_ClassName"].IsDummy ? "" : scriptField["m_ClassName"].AsString;
                            if (!string.IsNullOrEmpty(cls))
                                return string.IsNullOrEmpty(ns) ? cls : $"{ns}.{cls}";
                        }
                    }
                }
                // External MonoScript unavailable standalone: do not report generic "MonoBehaviour" as a type mismatch.
                return null;
            }

            return Enum.IsDefined(typeof(AssetClassID), info.TypeId)
                ? ((AssetClassID)info.TypeId).ToString()
                : $"Class_{info.TypeId}";
        }

        private AssetTypeValueField? TryReadMonoScriptField(InnerSession s, AssetTypeValueField scriptPtr, int extFileId, long extPathId)
        {
            if (extFileId == 0)
            {
                try
                {
                    return s.Inst.file.GetAssetInfo(extPathId) != null ? GetField(s, extPathId) : null;
                }
                catch
                {
                    return null;
                }
            }

            if (extFileId < 0 || extFileId > s.Inst.file.Metadata.Externals.Count)
                return null;

            string extRaw = s.Inst.file.Metadata.Externals[extFileId - 1].PathName.Replace('\\', '/');
            string extName = Path.GetFileName(extRaw);
            if (string.IsNullOrEmpty(extName))
                return null;

            if (bundle != null)
            {
                string? matchingEntry = EntryNames().FirstOrDefault(n =>
                    string.Equals(n, extName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(n.Replace('\\', '/')), extName, StringComparison.OrdinalIgnoreCase));
                if (matchingEntry != null)
                {
                    try
                    {
                        InnerSession sibling = GetSession(matchingEntry);
                        if (sibling.Inst.file.GetAssetInfo(extPathId) != null)
                            return GetField(sibling, extPathId);
                    }
                    catch
                    {
                        // Fall through to AssetsManager / DataDirectory lookup.
                    }
                }
            }

            try
            {
                AssetExternal ext = am.GetExtAsset(s.Inst, extFileId, extPathId, onlyGetInfo: false);
                if (ext.baseField != null && !ext.baseField.IsDummy)
                    return ext.baseField;
            }
            catch
            {
                // Fall back to DataDirectory external lookup below.
            }

            string candidate = PathUtil.Combine(dataDir, extName);
            if (!File.Exists(candidate))
            {
                string resCandidate = PathUtil.Combine(Path.Combine(dataDir, "Resources"), extName);
                if (File.Exists(resCandidate)) candidate = resCandidate;
                else return null;
            }

            try
            {
                AssetsFileInstance? depInst = am.Files.FirstOrDefault(f => string.Equals(f.path, candidate, StringComparison.OrdinalIgnoreCase))
                    ?? am.LoadAssetsFile(candidate, true);
                AssetFileInfo? msInfo = depInst.file.GetAssetInfo(extPathId);
                return msInfo == null ? null : am.GetBaseField(depInst, msInfo);
            }
            catch
            {
                return null;
            }
        }

        public int ResolveFileId(AssetContainer from, AssetContainer to)
        {
            if (from.Equals(to)) return 0;

            InnerSession s = GetSession(from.Inner);
            string targetInnerOrName = to.Inner ?? Path.GetFileName(to.File);
            IList<AssetsFileExternal> externals = s.Inst.file.Metadata.Externals;
            for (int i = 0; i < externals.Count; i++)
            {
                string extPath = externals[i].PathName.Replace('\\', '/');
                if (string.Equals(Path.GetFileName(extPath), Path.GetFileName(targetInnerOrName), StringComparison.OrdinalIgnoreCase) ||
                    extPath.EndsWith("/" + targetInnerOrName, StringComparison.OrdinalIgnoreCase))
                {
                    return i + 1;
                }
            }

            throw new ModPatchException(
                $"Cross-container reference from '{from.DisplayLocation}' to '{to.DisplayLocation}' is not in the source file's externals table.");
        }

        public void MarkDirty(AssetAddress address)
        {
            InnerSession s = GetSession(address.Inner);
            s.Dirty.Add(address.PathId);
        }

        public MemoryStream GetResourceStream(string resourceName, bool allowCreate)
        {
            if (resourceStreams.TryGetValue(resourceName, out MemoryStream? existing))
                return existing;

            byte[] data = allowCreate ? GetOrCreateResource(resourceName) : GetResource(resourceName);
            int cap = Math.Max(data.Length + 65536, data.Length + (data.Length / 8));
            var ms = new MemoryStream(cap);
            ms.Write(data, 0, data.Length);
            resourceStreams[resourceName] = ms;
            resources.Remove(resourceName);
            return ms;
        }

        public long AppendOrReplaceResourceSlice(string resourceName, long oldOffset, long oldSize, byte[] newData)
        {
            MemoryStream ms = GetResourceStream(resourceName, allowCreate: false);
            if (oldOffset < 0 || oldOffset + oldSize > ms.Length)
                throw new ModPatchException($"The data range ({oldOffset} + {oldSize}) is outside {resourceName} ({ms.Length} bytes).");

            string rangeKey = $"{resourceName}|{oldOffset}";
            if (oldSize > 0 && claimedRanges.Add(rangeKey))
            {
                if (newData.Length <= oldSize)
                {
                    ms.Position = oldOffset;
                    ms.Write(newData, 0, newData.Length);
                    long leftover = oldSize - newData.Length;
                    if (leftover > 0)
                        ZeroRange(ms, oldOffset + newData.Length, leftover);
                    modifiedResources.Add(resourceName);
                    return oldOffset;
                }

                ZeroRange(ms, oldOffset, oldSize);
            }

            return AppendResourceBytes(resourceName, newData, allowCreate: false);
        }

        public long AppendResourceBytes(string resourceName, byte[] data, bool allowCreate)
        {
            MemoryStream ms = GetResourceStream(resourceName, allowCreate);
            long offset = (ms.Length + 15L) & ~15L;
            long pad = offset - ms.Length;
            ms.Position = ms.Length;
            if (pad > 0)
            {
                byte[] zeros = new byte[pad];
                ms.Write(zeros, 0, zeros.Length);
            }
            ms.Write(data, 0, data.Length);
            modifiedResources.Add(resourceName);
            return offset;
        }

        public void FindOrCreateAudioResourceTarget(AssetContainer container, out string mSource, out string resName)
        {
            InnerSession s = GetSession(container.Inner);
            foreach (AssetFileInfo ac in s.Inst.file.GetAssetsOfType(AssetClassID.AudioClip))
            {
                AssetTypeValueField af = GetField(s, ac.PathId);
                AssetTypeValueField src = af["m_Resource.m_Source"];
                if (!src.IsDummy && !string.IsNullOrEmpty(src.AsString))
                {
                    mSource = src.AsString;
                    resName = Path.GetFileName(mSource);
                    return;
                }
            }

            string baseName = Path.GetFileNameWithoutExtension(s.Name);
            if (bundle != null)
            {
                string preferred = baseName + ".resource";
                resName = EntryNames().FirstOrDefault(n => string.Equals(n, preferred, StringComparison.OrdinalIgnoreCase))
                    ?? EntryNames().FirstOrDefault(n => n.EndsWith(".resource", StringComparison.OrdinalIgnoreCase))
                    ?? preferred;
                string firstEntry = bundle.file.BlockAndDirInfo.DirectoryInfos.Count > 0
                    ? Path.GetFileNameWithoutExtension(bundle.file.BlockAndDirInfo.DirectoryInfos[0].Name)
                    : baseName;
                mSource = $"archive:/{firstEntry}/{resName}";
            }
            else
            {
                resName = Path.GetFileNameWithoutExtension(filePath) + ".resource";
                mSource = resName;
            }
        }

        public long AllocateNextPathId(AssetContainer container)
        {
            InnerSession s = GetSession(container.Inner);
            long maxId = 0;
            foreach (AssetFileInfo info in s.Inst.file.AssetInfos)
                if (info.PathId > maxId) maxId = info.PathId;
            return maxId + 1L;
        }

        public (long PathId, AssetTypeValueField Field) CreateOrGetNamedAsset(AssetContainer container, int classId, string assetName)
        {
            InnerSession s = GetSession(container.Inner);
            foreach (AssetFileInfo info in s.Inst.file.GetAssetsOfType((AssetClassID)classId))
            {
                try
                {
                    AssetTypeValueField f = GetField(s, info.PathId);
                    AssetTypeValueField nf = f["m_Name"];
                    if (!nf.IsDummy && string.Equals(nf.AsString, assetName, StringComparison.OrdinalIgnoreCase))
                        return (info.PathId, f);
                }
                catch
                {
                    // skip unreadable asset
                }
            }

            long pathId = AllocateNextPathId(container);
            AssetTypeValueField field = CreateNewAssetField(s, pathId, classId);
            return (pathId, field);
        }

        public long AddAsset(AssetContainer container, int classId, AssetTypeValueField baseField, long? requestedPathId = null)
        {
            InnerSession s = GetSession(container.Inner);
            long pathId = requestedPathId ?? AllocateNextPathId(container);

            EnsureTypeTree(s, classId);
            foreach (TypeTreeType existingTt in s.Inst.file.Metadata.TypeTreeTypes)
            {
                if (existingTt.TypeBlob != null)
                    existingTt.StringBufferBytes ??= Array.Empty<byte>();
            }

            AssetFileInfo info = AssetFileInfo.Create(s.Inst.file, pathId, classId, am.ClassDatabase, false)
                ?? throw new ModPatchException($"Could not create asset info for TypeId {classId}");
            s.Inst.file.Metadata.AddAssetInfo(info);
            s.Fields[pathId] = baseField;
            s.Dirty.Add(pathId);
            return pathId;
        }

        public AssetTypeValueField CreateArrayElementTemplate(AssetTypeValueField arrayField)
            => ValueBuilder.DefaultValueFieldFromArrayTemplate(arrayField);

        public void RegisterAssetForLoad(AssetContainer container, long pathId, string containerKey)
        {
            InnerSession s = GetSession(container.Inner);

            foreach (AssetFileInfo pInfo in s.Inst.file.GetAssetsOfType(AssetClassID.PreloadData))
            {
                AssetTypeValueField pf = GetField(s, pInfo.PathId);
                AssetTypeValueField arr = pf["m_Assets.Array"];
                if (arr.IsDummy) continue;

                bool exists = arr.Children.Any(c => c["m_FileID"].AsInt == 0 && c["m_PathID"].AsLong == pathId);
                if (!exists)
                {
                    AssetTypeValueField elem = ValueBuilder.DefaultValueFieldFromArrayTemplate(arr);
                    elem["m_FileID"].AsInt = 0;
                    elem["m_PathID"].AsLong = pathId;
                    arr.Children.Add(elem);
                    s.Dirty.Add(pInfo.PathId);
                }
            }

            foreach (AssetFileInfo abInfo in s.Inst.file.GetAssetsOfType(AssetClassID.AssetBundle))
            {
                AssetTypeValueField abf = GetField(s, abInfo.PathId);
                AssetTypeValueField preload = abf["m_PreloadTable.Array"];
                AssetTypeValueField containerArr = abf["m_Container.Array"];
                if (preload.IsDummy || containerArr.IsDummy) continue;

                int preloadIndex = -1;
                for (int i = 0; i < preload.Children.Count; i++)
                {
                    if (preload.Children[i]["m_FileID"].AsInt == 0 && preload.Children[i]["m_PathID"].AsLong == pathId)
                    {
                        preloadIndex = i;
                        break;
                    }
                }
                if (preloadIndex < 0)
                {
                    preloadIndex = preload.Children.Count;
                    AssetTypeValueField pElem = ValueBuilder.DefaultValueFieldFromArrayTemplate(preload);
                    pElem["m_FileID"].AsInt = 0;
                    pElem["m_PathID"].AsLong = pathId;
                    preload.Children.Add(pElem);
                }

                bool inContainer = containerArr.Children.Any(c =>
                    string.Equals(c["first"].AsString, containerKey, StringComparison.OrdinalIgnoreCase));
                if (!inContainer)
                {
                    AssetTypeValueField cElem = ValueBuilder.DefaultValueFieldFromArrayTemplate(containerArr);
                    cElem["first"].AsString = containerKey;
                    cElem["second.preloadIndex"].AsInt = preloadIndex;
                    cElem["second.preloadSize"].AsInt = 1;
                    cElem["second.asset.m_FileID"].AsInt = 0;
                    cElem["second.asset.m_PathID"].AsLong = pathId;
                    containerArr.Children.Add(cElem);
                }
                s.Dirty.Add(abInfo.PathId);
            }
        }

        public string? CacheAddedSource(string subfolder, string fileName, string sourcePath)
        {
            try
            {
                string rel = Path.Combine("AddedAssets", subfolder, fileName).Replace('\\', '/');
                string manifestFull = PathUtil.Combine(dataDir, options.AddedAssetsManifestRelativePath);
                string manifestDir = Path.GetDirectoryName(manifestFull) ?? dataDir;
                string dest = Path.Combine(manifestDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(sourcePath, dest, overwrite: true);
                return rel;
            }
            catch
            {
                return null;
            }
        }

        public void RecordAddedAsset(AddedAssetRecord record) => addedBag?.Add(record);

        public List<(string Temp, string Final)> WriteTemporaryFiles()
        {
            var outputs = new List<(string Temp, string Final)>();

            string TempFor(string final, string suffix)
            {
                string t = final + suffix;
                TempFiles.Add(t);
                return t;
            }

            try
            {
                if (bundle == null)
                {
                    InnerSession s = sessions.Values.First();
                    if (s.Dirty.Count > 0)
                    {
                        ApplyChanges(s);
                        string temp = TempFor(filePath, ".patched.tmp");
                        using (FileStream fs = File.Open(temp, FileMode.Create))
                        using (var w = new AssetsFileWriter(fs))
                            s.Inst.file.Write(w);
                        outputs.Add((temp, filePath));
                    }

                    foreach (string name in modifiedResources)
                    {
                        string final = ResourcePath(name);
                        string temp = TempFor(final, ".patched.tmp");
                        if (resourceStreams.TryGetValue(name, out MemoryStream? ms))
                        {
                            using FileStream fs = File.Open(temp, FileMode.Create);
                            ms.Position = 0;
                            ms.CopyTo(fs);
                        }
                        else
                        {
                            File.WriteAllBytes(temp, resources[name]);
                        }
                        outputs.Add((temp, final));
                    }
                }
                else
                {
                    foreach (InnerSession s in sessions.Values.Where(x => x.Dirty.Count > 0))
                    {
                        ApplyChanges(s);
                        byte[] data;
                        using (var ms = new MemoryStream())
                        {
                            using (var w = new AssetsFileWriter(ms))
                                s.Inst.file.Write(w);
                            data = ms.ToArray();
                        }
                        SetEntryData(s.Name, data);
                    }

                    foreach (string name in modifiedResources)
                    {
                        byte[] resBytes = resourceStreams.TryGetValue(name, out MemoryStream? ms)
                            ? ms.ToArray()
                            : resources[name];
                        SetEntryData(name, resBytes);
                    }

                    AssetBundleCompressionType compression = options.BundleCompressionOverride
                        ?? (bundle.originalCompression == AssetBundleCompressionType.None
                            ? AssetBundleCompressionType.None
                            : AssetBundleCompressionType.LZ4);

                    if (compression == AssetBundleCompressionType.None)
                    {
                        string plainTemp = TempFor(filePath, ".patched.tmp");
                        using (FileStream fs = File.Open(plainTemp, FileMode.Create))
                        using (var w = new AssetsFileWriter(fs))
                            bundle.file.Write(w);
                        outputs.Add((plainTemp, filePath));
                    }
                    else
                    {
                        string packedTemp = TempFor(filePath, ".patched.tmp");
                        string label = Path.GetFileName(filePath);
                        log?.Invoke($"  [{label}] compressing ({compression}) ...");

                        long estSize = 65536;
                        foreach (AssetBundleDirectoryInfo d in bundle.file.BlockAndDirInfo.DirectoryInfos)
                            estSize += Math.Max(0L, d.DecompressedSize);
                        int initialCap = (int)Math.Min(int.MaxValue / 2, estSize + (estSize / 8));

                        using var plainMs = new MemoryStream(initialCap);
                        var pw = new AssetsFileWriter(plainMs);
                        if (compression == AssetBundleCompressionType.LZ4)
                        {
                            try
                            {
                                bundle.file.Write(pw);
                                pw.Flush();
                                BundleBlockFixer.WriteFastLz4(plainMs, packedTemp);
                            }
                            finally
                            {
                                try { pw.Dispose(); } catch { }
                            }
                        }
                        else
                        {
                            var plainFile = new AssetBundleFile();
                            try
                            {
                                bundle.file.Write(pw);
                                pw.Flush();
                                plainMs.Position = 0;
                                plainFile.Read(new AssetsFileReader(plainMs));
                                using (FileStream fs = File.Open(packedTemp, FileMode.Create))
                                using (var w = new AssetsFileWriter(fs))
                                    plainFile.Pack(w, compression, false, null);
                            }
                            finally
                            {
                                try { plainFile.Close(); } catch { }
                                try { pw.Dispose(); } catch { }
                            }

                            int fixedBlocks = BundleBlockFixer.Fix(packedTemp);
                            if (fixedBlocks > 0) log?.Invoke($"  [{label}] fixed {fixedBlocks} wrongly marked block(s)");
                        }

                        outputs.Add((packedTemp, filePath));
                    }
                }
            }
            finally
            {
                foreach (MemoryStream ms in resourceStreams.Values)
                {
                    try { ms.Dispose(); } catch { }
                }
                resourceStreams.Clear();
            }

            return outputs;
        }

        private InnerSession GetSession(string? inner)
        {
            string name = inner ?? Path.GetFileName(filePath);
            if (sessions.TryGetValue(name, out InnerSession? existing)) return existing;

            AssetsFileInstance inst;
            if (bundle == null)
            {
                string readPath = backups.GetOriginalReadPath(filePath);
                byte[] data = File.ReadAllBytes(readPath);
                inst = am.LoadAssetsFile(new MemoryStream(data), filePath, false);
            }
            else
            {
                byte[] data = ReadBundleEntry(name)
                    ?? throw new ModPatchException($"'{name}' is not inside bundle '{relGameFile}'. Entries: {string.Join(", ", EntryNames())}");
                inst = am.LoadAssetsFile(new MemoryStream(data), Path.Combine(bundle.path, name), false);
                inst.parentBundle = bundle;
            }

            LoadTypeData(inst);

            var s = new InnerSession { Name = name, Inst = inst };
            sessions[name] = s;
            return s;
        }

        private void LoadTypeData(AssetsFileInstance inst)
        {
            string version = inst.file.Metadata.UnityVersion;
            if (version == "0.0.0" && inst.parentBundle != null)
                version = inst.parentBundle.file.Header.EngineVersion;
            if (version == "0.0.0") return;

            try { am.LoadClassDatabaseFromPackage(version); }
            catch { /* bundle has embedded type tree */ }
        }

        private AssetTypeValueField GetField(InnerSession s, long pathId)
        {
            if (s.Fields.TryGetValue(pathId, out AssetTypeValueField? cached)) return cached;

            AssetFileInfo info = s.Inst.file.GetAssetInfo(pathId)
                ?? throw new ModPatchException($"No asset with PathID {pathId} in {s.Name}");

            AssetTypeValueField? field = am.GetBaseField(s.Inst, info);
            if (field == null || field.IsDummy)
                throw new ModPatchException($"Asset #{pathId} in {s.Name} could not be read (type information missing?)");

            s.Fields[pathId] = field;
            return field;
        }

        private AssetTypeValueField CreateNewAssetField(InnerSession s, long pathId, int typeId)
        {
            EnsureTypeTree(s, typeId);

            foreach (TypeTreeType existingTt in s.Inst.file.Metadata.TypeTreeTypes)
            {
                if (existingTt.TypeBlob != null)
                    existingTt.StringBufferBytes ??= Array.Empty<byte>();
            }

            AssetFileInfo info = AssetFileInfo.Create(s.Inst.file, pathId, typeId, am.ClassDatabase, false)
                ?? throw new ModPatchException($"Could not create asset info for TypeId {typeId}");
            s.Inst.file.Metadata.AddAssetInfo(info);

            AssetTypeValueField field = am.CreateValueBaseField(s.Inst, typeId);
            if (field == null || field.IsDummy)
                throw new ModPatchException($"Could not create template field for TypeId {typeId}");

            s.Fields[pathId] = field;
            return field;
        }

        private void EnsureTypeTree(InnerSession s, int typeId)
        {
            if (s.Inst.file.Metadata.FindTypeTreeTypeByID(typeId) != null)
                return;

            TypeTreeType? donor = null;
            foreach (InnerSession other in sessions.Values)
            {
                donor = other.Inst.file.Metadata.FindTypeTreeTypeByID(typeId);
                if (donor != null) break;
            }

            if (donor == null)
            {
                foreach (string candidate in new[] { "sharedassets1.assets", "sharedassets0.assets", "resources.assets" })
                {
                    string full = Path.Combine(dataDir, candidate);
                    if (!File.Exists(full)) continue;
                    try
                    {
                        AssetsFileInstance dInst = am.LoadAssetsFile(full, false);
                        donor = dInst.file.Metadata.FindTypeTreeTypeByID(typeId);
                        if (donor != null) break;
                    }
                    catch { }
                }
            }

            if (donor == null && am.ClassDatabase != null)
                donor = ClassDatabaseToTypeTree.Convert(am.ClassDatabase, typeId, false);

            if (donor != null)
            {
                if (donor.TypeBlob != null)
                    donor.StringBufferBytes ??= Array.Empty<byte>();
                donor.TypeDependencies ??= Array.Empty<int>();
                s.Inst.file.Metadata.TypeTreeTypes.Add(donor);
            }
        }

        private string ResourcePath(string resName) => PathUtil.Combine(Path.GetDirectoryName(filePath)!, resName);

        private byte[] GetResource(string resName)
        {
            if (resources.TryGetValue(resName, out byte[]? cached)) return cached;

            byte[] data;
            if (bundle != null)
            {
                data = ReadBundleEntry(resName)
                    ?? throw new ModPatchException($"Resource '{resName}' is not inside bundle '{relGameFile}'. Entries: {string.Join(", ", EntryNames())}");
            }
            else
            {
                string path = ResourcePath(resName);
                if (!File.Exists(path))
                    throw new ModPatchException($"Resource file '{path}' not found.");
                string resReadPath = backups.GetOriginalReadPath(path);
                data = File.ReadAllBytes(resReadPath);
            }

            resources[resName] = data;
            return data;
        }

        private byte[] GetOrCreateResource(string resName)
        {
            if (resources.TryGetValue(resName, out byte[]? cached)) return cached;

            byte[]? data = null;
            if (bundle != null)
            {
                data = ReadBundleEntry(resName);
            }
            else
            {
                string path = ResourcePath(resName);
                if (File.Exists(path))
                {
                    string resReadPath = backups.GetOriginalReadPath(path);
                    data = File.ReadAllBytes(resReadPath);
                }
            }

            data ??= Array.Empty<byte>();
            resources[resName] = data;
            return data;
        }

        private IEnumerable<string> EntryNames()
            => bundle!.file.BlockAndDirInfo.DirectoryInfos.Select(d => d.Name);

        private byte[]? ReadBundleEntry(string name)
        {
            foreach (AssetBundleDirectoryInfo d in bundle!.file.BlockAndDirInfo.DirectoryInfos)
            {
                if (d.Name == name)
                {
                    AssetsFileReader reader = bundle.file.DataReader;
                    reader.Position = d.Offset;
                    return reader.ReadBytes((int)d.DecompressedSize);
                }
            }
            return null;
        }

        private static void ZeroRange(MemoryStream ms, long offset, long length)
        {
            ms.Position = offset;
            long remaining = length;
            while (remaining > 0)
            {
                int chunk = (int)Math.Min(remaining, ZeroChunk.Length);
                ms.Write(ZeroChunk, 0, chunk);
                remaining -= chunk;
            }
        }

        private static void ApplyChanges(InnerSession s)
        {
            foreach (long pathId in s.Dirty)
            {
                AssetFileInfo info = s.Inst.file.GetAssetInfo(pathId)!;
                info.SetNewData(s.Fields[pathId]);
            }
        }

        private void SetEntryData(string name, byte[] data)
        {
            foreach (AssetBundleDirectoryInfo d in bundle!.file.BlockAndDirInfo.DirectoryInfos)
            {
                if (d.Name == name)
                {
                    d.SetNewData(data);
                    return;
                }
            }

            IList<AssetBundleDirectoryInfo>? list = bundle.file.BlockAndDirInfo.DirectoryInfos;
            if (list != null)
            {
                var added = new AssetBundleDirectoryInfo { Name = name, Offset = 0, DecompressedSize = data.Length, Flags = 0 };
                added.SetNewData(data);
                list.Add(added);
                return;
            }

            throw new ModPatchException($"'{name}' is not inside bundle '{relGameFile}'. Entries: {string.Join(", ", EntryNames())}");
        }
    }
}
