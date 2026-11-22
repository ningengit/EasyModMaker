using System.Globalization;
using System.Reflection;
using System.Text;
using PlainAndEasyInjector.Logging;

namespace PlainAndEasyInjector;

/// <summary>Metadata for an asset added at patch time (read from the added-assets manifest).</summary>
public sealed class AddedAssetInfo
{
    public string Name { get; set; } = "";
    public string AssetName { get; set; } = "";
    public string Kind { get; set; } = "";
    public string File { get; set; } = "";
    public string? Inner { get; set; }
    public long PathId { get; set; }
    public long TexturePathId { get; set; }
    public float PixelsPerUnit { get; set; } = 100f;
    public string? CacheFile { get; set; }
}

/// <summary>
/// Runtime lookup for assets added at patch time (<c>AddAudio</c>, <c>AddTexture</c>, <c>AddSprite</c>).
/// Assets are scoped to the bundle/scene area they were added to and only returned while that area is active.
/// Uses reflection for UnityEngine types so <c>PlainAndEasyInjector</c> stays standalone cleanly.
/// </summary>
public static class Assets
{
    private static readonly object Gate = new();
    private static List<AddedAssetInfo>? cachedEntries;
    private static string? cachedManifestPath;
    private static DateTime cachedWriteUtc;
    private static readonly Dictionary<string, object> FallbackCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Relative path under the game's *_Data folder where the added-assets manifest lives
    /// (for example <c>"Mods/added_assets.json"</c> or <c>"MyMod/added_assets.json"</c>).
    /// Fallback <c>CacheFile</c> paths resolve relative to this file's directory.
    /// </summary>
    public static string ManifestRelativePath { get; set; } = "Mods/added_assets.json";

    /// <summary>Optional override for the game's *_Data folder (mainly for testing outside Unity).</summary>
    public static string? DataFolderOverride { get; set; }

    /// <summary>Optional override simulating the active scene/area name (mainly for testing outside Unity).</summary>
    public static string? ActiveAreaOverride { get; set; }

    /// <summary>Optional override simulating the set of currently loaded scene names.</summary>
    public static IReadOnlyList<string>? ActiveScenesOverride { get; set; }

    /// <summary>Finds an added <c>AudioClip</c> by name if its bundle/scene area is currently active.</summary>
    public static UnityEngine.AudioClip? GetAudio(string name)
        => GetAsset(name, "Audio", typeof(UnityEngine.AudioClip)) as UnityEngine.AudioClip;

    /// <summary>Typed helper returning the added <c>AudioClip</c> cast to <typeparamref name="T"/>.</summary>
    public static T? GetAudio<T>(string name) where T : class
        => GetAudio(name) as T;

    /// <summary>Finds an added <c>Texture2D</c> by name if its bundle/scene area is currently active.</summary>
    public static UnityEngine.Texture2D? GetTexture(string name)
        => GetAsset(name, "Texture", typeof(UnityEngine.Texture2D)) as UnityEngine.Texture2D;

    /// <summary>Typed helper returning the added <c>Texture2D</c> cast to <typeparamref name="T"/>.</summary>
    public static T? GetTexture<T>(string name) where T : class
        => GetTexture(name) as T;

    /// <summary>
    /// Finds an added <c>Sprite</c> by base name (without the <c>"_Spr"</c> suffix; if supplied, it is stripped
    /// automatically) if its bundle/scene area is currently active.
    /// </summary>
    public static UnityEngine.Sprite? GetSprite(string name)
        => GetAsset(name, "Sprite", typeof(UnityEngine.Sprite)) as UnityEngine.Sprite;

    /// <summary>Typed helper returning the added <c>Sprite</c> cast to <typeparamref name="T"/>.</summary>
    public static T? GetSprite<T>(string name) where T : class
        => GetSprite(name) as T;

    /// <summary>Creates a runtime <c>UnityEngine.Sprite</c> from an existing <c>UnityEngine.Texture2D</c>.</summary>
    public static UnityEngine.Sprite? MakeSprite(UnityEngine.Texture2D texture, float pixelsPerUnit = 100f)
        => MakeSprite((object)texture, pixelsPerUnit);

    /// <summary>Creates a runtime <c>UnityEngine.Sprite</c> from a <c>UnityEngine.Texture2D</c> object.</summary>
    public static UnityEngine.Sprite? MakeSprite(object texture, float pixelsPerUnit = 100f)
    {
        if (texture == null) throw new ArgumentNullException(nameof(texture));
        Type? texType = FindUnityType("UnityEngine.Texture2D", "UnityEngine.CoreModule");
        Type? sprType = FindUnityType("UnityEngine.Sprite", "UnityEngine.CoreModule");
        Type? rectType = FindUnityType("UnityEngine.Rect", "UnityEngine.CoreModule");
        Type? vec2Type = FindUnityType("UnityEngine.Vector2", "UnityEngine.CoreModule");
        if (texType == null || sprType == null || rectType == null || vec2Type == null)
            return null;

        int width = Convert.ToInt32(texType.GetProperty("width")?.GetValue(texture) ?? 0);
        int height = Convert.ToInt32(texType.GetProperty("height")?.GetValue(texture) ?? 0);
        if (width <= 0 || height <= 0) return null;

        object rect = Activator.CreateInstance(rectType, 0f, 0f, (float)width, (float)height)!;
        object pivot = Activator.CreateInstance(vec2Type, 0.5f, 0.5f)!;

        MethodInfo? create = sprType.GetMethod(
            "Create",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { texType, rectType, vec2Type, typeof(float) },
            null);
        if (create == null) return null;

        object? sprite = create.Invoke(null, new[] { texture, rect, pivot, pixelsPerUnit });
        if (sprite != null)
        {
            string? texName = texType.GetProperty("name")?.GetValue(texture) as string;
            if (!string.IsNullOrEmpty(texName))
                sprType.GetProperty("name")?.SetValue(sprite, texName.EndsWith("_Spr", StringComparison.OrdinalIgnoreCase) ? texName : texName + "_Spr");
        }
        return sprite as UnityEngine.Sprite;
    }

    /// <summary>Typed helper creating a runtime <c>Sprite</c> cast to <typeparamref name="T"/>.</summary>
    public static T? MakeSprite<T>(object texture, float pixelsPerUnit = 100f) where T : class
        => MakeSprite(texture, pixelsPerUnit) as T;

    /// <summary>Forces <c>added_assets.json</c> to be re-read on the next lookup.</summary>
    public static void Reload()
    {
        lock (Gate)
        {
            cachedEntries = null;
            cachedManifestPath = null;
            cachedWriteUtc = default;
            FallbackCache.Clear();
        }
    }

    /// <summary>Returns the manifest entry matching <paramref name="name"/> and <paramref name="kind"/>, or <c>null</c>.</summary>
    public static AddedAssetInfo? FindEntry(string name, string kind)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string lookup = kind.Equals("Sprite", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith("_Spr", StringComparison.OrdinalIgnoreCase)
            ? name.Substring(0, name.Length - 4)
            : name;
        string expectedAsset = kind.Equals("Sprite", StringComparison.OrdinalIgnoreCase)
            ? lookup + "_Spr"
            : lookup;

        List<AddedAssetInfo> entries = GetEntries();
        return entries.FirstOrDefault(e =>
            string.Equals(e.Kind, kind, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(e.Name, lookup, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(e.AssetName, expectedAsset, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Returns whether the area/scene owning <paramref name="entry"/> is currently loaded.</summary>
    public static bool IsAreaActive(AddedAssetInfo entry)
    {
        if (entry == null) return false;

        var activeScenes = GetActiveSceneNames(out HashSet<int> activeBuildIndices);
        if (activeScenes.Count == 0 && activeBuildIndices.Count == 0)
        {
            // No SceneManager/override info available outside Unity -> deny unless an explicit scene/area matches.
            return false;
        }

        // Check inner bundle asset first (e.g. "BuildPlayer-DOLL_LAB.sharedAssets" -> "DOLL_LAB")
        if (!string.IsNullOrWhiteSpace(entry.Inner))
        {
            string? innerScene = ExtractInnerSceneName(entry.Inner);
            if (!string.IsNullOrEmpty(innerScene))
            {
                foreach (string scene in activeScenes)
                {
                    if (string.Equals(scene, innerScene, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }

        // Check loose files or bundles without BuildPlayer-* scene names
        string fileName = Path.GetFileName(entry.File);
        string fileStem = Path.GetFileNameWithoutExtension(entry.File);

        if (fileName.Equals("resources.assets", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryParseIndexSuffix(fileStem, "sharedassets", out int saIndex) ||
            TryParseIndexSuffix(fileStem, "level", out saIndex))
        {
            if (activeBuildIndices.Contains(saIndex))
                return true;
        }

        string bundleBase = StripSceneBundleSuffix(fileStem);
        foreach (string scene in activeScenes)
        {
            if (string.Equals(scene, fileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scene, fileStem, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(scene, bundleBase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static object? GetAsset(string name, string kind, Type? unityType)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        AddedAssetInfo? entry = FindEntry(name, kind);
        if (entry != null)
        {
            if (!IsAreaActive(entry))
            {
                string active = string.Join(", ", GetActiveSceneNames(out _));
                PaeLog.Write(
                    LogLevel.Warning,
                    "Assets",
                    $"Cannot load {kind} '{name}': belongs to '{entry.File}'" +
                    (entry.Inner != null ? $" > '{entry.Inner}'" : "") +
                    $", active scene(s): [{(active.Length > 0 ? active : "none")}].");
                return null;
            }

            if (unityType != null)
            {
                object? loaded = FindLoadedUnityObject(unityType, entry.AssetName)
                    ?? (entry.Name != entry.AssetName ? FindLoadedUnityObject(unityType, entry.Name) : null);
                if (loaded != null) return loaded;

                object? fallback = TryLoadFallback(entry);
                if (fallback != null) return fallback;
            }

            PaeLog.Write(LogLevel.Warning, "Assets", $"{kind} '{entry.AssetName}' is registered for this area but no loaded Unity object was found.");
            return null;
        }

        // Not in added_assets.json: check loaded Unity objects by name if in Unity
        if (unityType != null)
        {
            string lookupName = kind.Equals("Sprite", StringComparison.OrdinalIgnoreCase) &&
                                !name.EndsWith("_Spr", StringComparison.OrdinalIgnoreCase)
                ? name + "_Spr"
                : name;
            return FindLoadedUnityObject(unityType, lookupName) ?? FindLoadedUnityObject(unityType, name);
        }

        return null;
    }

    private static object? TryLoadFallback(AddedAssetInfo entry)
    {
        string key = $"{entry.Kind}:{entry.AssetName}:{entry.File}:{entry.Inner}";
        lock (Gate)
        {
            if (FallbackCache.TryGetValue(key, out object? existing))
                return existing;
        }

        if (string.IsNullOrWhiteSpace(entry.CacheFile)) return null;
        string? dataDir = ResolveDataFolder();
        if (dataDir == null) return null;

        string manifestFullPath = CombineRelativePath(dataDir, ManifestRelativePath);
        string manifestDir = Path.GetDirectoryName(manifestFullPath) ?? dataDir;
        string fullPath = CombineRelativePath(manifestDir, entry.CacheFile!);
        if (!File.Exists(fullPath)) return null;

        try
        {
            object? created = null;
            if (entry.Kind.Equals("Texture", StringComparison.OrdinalIgnoreCase))
            {
                created = LoadTextureFromFile(fullPath, entry.AssetName);
            }
            else if (entry.Kind.Equals("Sprite", StringComparison.OrdinalIgnoreCase))
            {
                object? tex = FindLoadedUnityObject(FindUnityType("UnityEngine.Texture2D", "UnityEngine.CoreModule"), entry.Name)
                    ?? LoadTextureFromFile(fullPath, entry.Name);
                if (tex != null)
                {
                    created = MakeSprite(tex, entry.PixelsPerUnit > 0f ? entry.PixelsPerUnit : 100f);
                }
            }
            else if (entry.Kind.Equals("Audio", StringComparison.OrdinalIgnoreCase) &&
                     fullPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            {
                created = LoadWavAudioClipFromFile(fullPath, entry.AssetName);
            }

            if (created != null)
            {
                lock (Gate) FallbackCache[key] = created;
            }
            return created;
        }
        catch (Exception ex)
        {
            PaeLog.Write(LogLevel.Warning, "Assets", $"Fallback load failed for '{entry.AssetName}': {ex.Message}");
            return null;
        }
    }

    private static object? LoadTextureFromFile(string pngPath, string assetName)
    {
        Type? texType = FindUnityType("UnityEngine.Texture2D", "UnityEngine.CoreModule");
        Type? imgConv = FindUnityType("UnityEngine.ImageConversion", "UnityEngine.ImageConversionModule");
        if (texType == null || imgConv == null) return null;

        object? tex = Activator.CreateInstance(texType, 2, 2);
        if (tex == null) return null;

        byte[] bytes = File.ReadAllBytes(pngPath);
        MethodInfo? loadImage = imgConv.GetMethod(
            "LoadImage",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { texType, typeof(byte[]) },
            null);
        if (loadImage == null) return null;

        bool ok = Convert.ToBoolean(loadImage.Invoke(null, new[] { tex, bytes }) ?? false);
        if (!ok) return null;

        texType.GetProperty("name")?.SetValue(tex, assetName);
        return tex;
    }

    private static object? LoadWavAudioClipFromFile(string wavPath, string assetName)
    {
        byte[] wav = File.ReadAllBytes(wavPath);
        if (wav.Length < 44 || BitConverter.ToInt32(wav, 0) != 0x46464952) return null;

        int channels = 0, sampleRate = 0, bits = 0;
        byte[]? pcm = null;
        int pos = 12;
        while (pos + 8 <= wav.Length)
        {
            int id = BitConverter.ToInt32(wav, pos);
            uint size = BitConverter.ToUInt32(wav, pos + 4);
            int body = pos + 8;
            if (id == 0x20746D66 && body + 16 <= wav.Length)
            {
                short fmt = BitConverter.ToInt16(wav, body);
                channels = BitConverter.ToInt16(wav, body + 2);
                sampleRate = BitConverter.ToInt32(wav, body + 4);
                bits = BitConverter.ToInt16(wav, body + 14);
                if ((fmt != 1 && fmt != unchecked((short)0xFFFE)) || bits != 16 || channels < 1 || channels > 2)
                    return null;
            }
            else if (id == 0x61746164 && channels > 0)
            {
                int len = (int)Math.Min(size, (uint)(wav.Length - body));
                len -= len % (2 * channels);
                pcm = new byte[len];
                Buffer.BlockCopy(wav, body, pcm, 0, len);
                break;
            }
            long next = (long)body + size + (size & 1);
            if (next > wav.Length) break;
            pos = (int)next;
        }
        if (pcm == null || pcm.Length == 0) return null;

        Type? clipType = FindUnityType("UnityEngine.AudioClip", "UnityEngine.AudioModule");
        if (clipType == null) return null;
        MethodInfo? create = clipType.GetMethod(
            "Create",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(string), typeof(int), typeof(int), typeof(int), typeof(bool) },
            null);
        if (create == null) return null;

        int frames = pcm.Length / (2 * channels);
        float[] samples = new float[pcm.Length / 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;

        object? clip = create.Invoke(null, new object[] { assetName, frames, channels, sampleRate, false });
        if (clip == null) return null;

        MethodInfo? setData = clipType.GetMethod("SetData", new[] { typeof(float[]), typeof(int) });
        setData?.Invoke(clip, new object[] { samples, 0 });
        return clip;
    }

    private static object? FindLoadedUnityObject(Type? unityType, string objectName)
    {
        if (unityType == null) return null;
        Type? resourcesType = FindUnityType("UnityEngine.Resources", "UnityEngine.CoreModule");
        Type? objType = FindUnityType("UnityEngine.Object", "UnityEngine.CoreModule");
        if (resourcesType == null || objType == null) return null;

        MethodInfo? findAll = resourcesType.GetMethod(
            "FindObjectsOfTypeAll",
            BindingFlags.Public | BindingFlags.Static,
            null,
            new[] { typeof(Type) },
            null);
        if (findAll == null) return null;

        PropertyInfo? nameProp = objType.GetProperty("name", BindingFlags.Public | BindingFlags.Instance);
        if (findAll.Invoke(null, new object[] { unityType }) is Array items)
        {
            foreach (object? item in items)
            {
                if (item == null) continue;
                string? itemName = nameProp?.GetValue(item) as string;
                if (string.Equals(itemName, objectName, StringComparison.OrdinalIgnoreCase))
                    return item;
            }
        }
        return null;
    }

    private static List<string> GetActiveSceneNames(out HashSet<int> buildIndices)
    {
        buildIndices = new HashSet<int>();
        var list = new List<string>();

        if (ActiveScenesOverride != null)
        {
            foreach (string s in ActiveScenesOverride)
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            return list;
        }

        if (!string.IsNullOrWhiteSpace(ActiveAreaOverride))
        {
            list.Add(ActiveAreaOverride!.Trim());
            return list;
        }

        Type? sceneMgr = FindUnityType("UnityEngine.SceneManagement.SceneManager", "UnityEngine.CoreModule");
        Type? sceneType = FindUnityType("UnityEngine.SceneManagement.Scene", "UnityEngine.CoreModule");
        if (sceneMgr == null || sceneType == null) return list;

        try
        {
            PropertyInfo? countProp = sceneMgr.GetProperty("sceneCount", BindingFlags.Public | BindingFlags.Static);
            MethodInfo? getAt = sceneMgr.GetMethod("GetSceneAt", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(int) }, null);
            PropertyInfo? nameProp = sceneType.GetProperty("name", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? loadedProp = sceneType.GetProperty("isLoaded", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? idxProp = sceneType.GetProperty("buildIndex", BindingFlags.Public | BindingFlags.Instance);

            if (countProp != null && getAt != null && nameProp != null)
            {
                int count = Convert.ToInt32(countProp.GetValue(null) ?? 0);
                for (int i = 0; i < count; i++)
                {
                    object? sc = getAt.Invoke(null, new object[] { i });
                    if (sc == null) continue;
                    bool isLoaded = loadedProp == null || Convert.ToBoolean(loadedProp.GetValue(sc) ?? true);
                    if (!isLoaded) continue;
                    string? scName = nameProp.GetValue(sc) as string;
                    if (!string.IsNullOrEmpty(scName)) list.Add(scName);
                    if (idxProp != null)
                    {
                        int bIdx = Convert.ToInt32(idxProp.GetValue(sc) ?? -1);
                        if (bIdx >= 0) buildIndices.Add(bIdx);
                    }
                }
            }

            if (list.Count == 0)
            {
                MethodInfo? getActive = sceneMgr.GetMethod("GetActiveScene", BindingFlags.Public | BindingFlags.Static);
                object? active = getActive?.Invoke(null, null);
                if (active != null)
                {
                    string? scName = nameProp?.GetValue(active) as string;
                    if (!string.IsNullOrEmpty(scName)) list.Add(scName);
                    if (idxProp != null)
                    {
                        int bIdx = Convert.ToInt32(idxProp.GetValue(active) ?? -1);
                        if (bIdx >= 0) buildIndices.Add(bIdx);
                    }
                }
            }
        }
        catch { /* ignore reflection errors */ }

        return list;
    }

    private static string? ExtractInnerSceneName(string inner)
    {
        string s = inner.Trim();
        if (s.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(0, s.Length - ".sharedAssets".Length);
        else if (s.EndsWith(".assets", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(0, s.Length - ".assets".Length);

        if (s.StartsWith("BuildPlayer-", StringComparison.OrdinalIgnoreCase))
            s = s.Substring("BuildPlayer-".Length);

        if (s.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase))
            return null;

        return s.Length > 0 ? s : null;
    }

    private static bool TryParseIndexSuffix(string stem, string prefix, out int index)
    {
        index = -1;
        if (!stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string rest = stem.Substring(prefix.Length);
        return rest.Length > 0 && int.TryParse(rest, NumberStyles.Integer, CultureInfo.InvariantCulture, out index);
    }

    private static string StripSceneBundleSuffix(string stem)
    {
        foreach (string suffix in new[] { "_scenes", "-scenes", "_scene", "-scene" })
        {
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && stem.Length > suffix.Length)
                return stem.Substring(0, stem.Length - suffix.Length);
        }
        return stem;
    }

    private static List<AddedAssetInfo> GetEntries()
    {
        string? dataDir = ResolveDataFolder();
        string? path = dataDir == null ? null : CombineRelativePath(dataDir, ManifestRelativePath);
        lock (Gate)
        {
            if (path == null || !File.Exists(path))
            {
                cachedManifestPath = path;
                cachedEntries = new List<AddedAssetInfo>();
                cachedWriteUtc = default;
                return cachedEntries;
            }

            DateTime mtime = File.GetLastWriteTimeUtc(path);
            if (cachedEntries != null &&
                string.Equals(cachedManifestPath, path, StringComparison.OrdinalIgnoreCase) &&
                cachedWriteUtc == mtime)
            {
                return cachedEntries;
            }

            try
            {
                cachedEntries = SimpleArrayJson.ParseAddedAssets(File.ReadAllText(path, Encoding.UTF8));
                cachedManifestPath = path;
                cachedWriteUtc = mtime;
            }
            catch (Exception ex)
            {
                PaeLog.Write(LogLevel.Error, "Assets", $"Failed to read added_assets.json: {ex.Message}");
                cachedEntries = new List<AddedAssetInfo>();
            }
            return cachedEntries;
        }
    }

    private static string CombineRelativePath(string root, string relativePath)
    {
        string normalized = (relativePath ?? "").Trim()
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);
        return normalized.Length == 0 ? root : Path.Combine(root, normalized);
    }

    private static string? ResolveDataFolder()
    {
        if (!string.IsNullOrWhiteSpace(DataFolderOverride))
            return DataFolderOverride;

        try
        {
            Type? app = FindUnityType("UnityEngine.Application", "UnityEngine.CoreModule");
            PropertyInfo? sa = app?.GetProperty("streamingAssetsPath", BindingFlags.Public | BindingFlags.Static);
            string? streamingPath = sa?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(streamingPath))
                return Path.GetDirectoryName(streamingPath);
        }
        catch { }

        string baseDir = AppContext.BaseDirectory;
        if (File.Exists(CombineRelativePath(baseDir, ManifestRelativePath)))
            return baseDir;
        string? parent = Directory.GetParent(baseDir)?.Parent?.FullName;
        if (parent != null && File.Exists(CombineRelativePath(parent, ManifestRelativePath)))
            return parent;
        return null;
    }

    private static Type? FindUnityType(string fullName, string assemblyName)
    {
        Type? direct = Type.GetType($"{fullName}, {assemblyName}", throwOnError: false);
        if (direct != null) return direct;

        direct = Type.GetType($"{fullName}, UnityEngine", throwOnError: false);
        if (direct != null) return direct;

        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? t = asm.GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    /// <summary>Zero-dependency JSON parser for added_assets.json on netstandard2.1 and net10.0 (supports schema v1 envelope and legacy arrays).</summary>
    private static class SimpleArrayJson
    {
        public static List<AddedAssetInfo> ParseAddedAssets(string json)
        {
            var result = new List<AddedAssetInfo>();
            int i = 0;
            Skip(json, ref i);
            char first = Peek(json, i);
            if (first == '[')
                return ReadAssetArray(json, ref i);

            if (first == '{')
            {
                i++; // skip '{'
                while (i < json.Length)
                {
                    Skip(json, ref i);
                    char c = Peek(json, i);
                    if (c == '}') { i++; break; }
                    if (c == ',') { i++; continue; }
                    if (c != '"') break;

                    string key = ReadString(json, ref i);
                    Skip(json, ref i);
                    if (Peek(json, i) == ':') i++;
                    Skip(json, ref i);

                    if (key.Equals("assets", StringComparison.OrdinalIgnoreCase) && Peek(json, i) == '[')
                        result = ReadAssetArray(json, ref i);
                    else
                        SkipJsonValue(json, ref i);
                }
            }
            return result;
        }

        private static List<AddedAssetInfo> ReadAssetArray(string json, ref int i)
        {
            var result = new List<AddedAssetInfo>();
            if (Peek(json, i) != '[') return result;
            i++;

            while (i < json.Length)
            {
                Skip(json, ref i);
                char c = Peek(json, i);
                if (c == ']') { i++; break; }
                if (c == ',') { i++; continue; }
                if (c != '{') break;

                result.Add(ReadObject(json, ref i));
            }
            return result;
        }

        private static AddedAssetInfo ReadObject(string s, ref int i)
        {
            var item = new AddedAssetInfo();
            i++; // skip '{'
            while (i < s.Length)
            {
                Skip(s, ref i);
                char c = Peek(s, i);
                if (c == '}') { i++; break; }
                if (c == ',') { i++; continue; }
                if (c != '"') break;

                string key = ReadString(s, ref i);
                Skip(s, ref i);
                if (Peek(s, i) == ':') i++;
                Skip(s, ref i);

                char next = Peek(s, i);
                if (next == '{' || next == '[')
                {
                    SkipJsonValue(s, ref i);
                    continue;
                }

                string? val = ReadScalar(s, ref i);
                if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)) item.Name = val ?? "";
                else if (key.Equals("AssetName", StringComparison.OrdinalIgnoreCase)) item.AssetName = val ?? "";
                else if (key.Equals("Kind", StringComparison.OrdinalIgnoreCase)) item.Kind = val ?? "";
                else if (key.Equals("File", StringComparison.OrdinalIgnoreCase)) item.File = val ?? "";
                else if (key.Equals("Inner", StringComparison.OrdinalIgnoreCase)) item.Inner = val;
                else if (key.Equals("PathId", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pid)) item.PathId = pid;
                }
                else if (key.Equals("TexturePathId", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long tpid)) item.TexturePathId = tpid;
                }
                else if (key.Equals("PixelsPerUnit", StringComparison.OrdinalIgnoreCase))
                {
                    if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out float ppu)) item.PixelsPerUnit = ppu;
                }
                else if (key.Equals("CacheFile", StringComparison.OrdinalIgnoreCase)) item.CacheFile = val;
            }
            return item;
        }

        private static void SkipJsonValue(string s, ref int i)
        {
            Skip(s, ref i);
            char c = Peek(s, i);
            if (c == '"') { ReadString(s, ref i); return; }
            if (c == '{' || c == '[')
            {
                char open = c;
                char close = c == '{' ? '}' : ']';
                int depth = 0;
                while (i < s.Length)
                {
                    Skip(s, ref i);
                    char cur = Peek(s, i);
                    if (cur == '"') { ReadString(s, ref i); continue; }
                    if (cur == open) depth++;
                    else if (cur == close) { depth--; i++; if (depth <= 0) break; continue; }
                    i++;
                }
                return;
            }
            ReadScalar(s, ref i);
        }

        private static string? ReadScalar(string s, ref int i)
        {
            char c = Peek(s, i);
            if (c == '"') return ReadString(s, ref i);
            if (c == 'n' && s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0)
            {
                i += 4;
                return null;
            }
            int start = i;
            while (i < s.Length && s[i] != ',' && s[i] != '}' && s[i] != ']' && !char.IsWhiteSpace(s[i]))
                i++;
            return s.Substring(start, i - start);
        }

        private static string ReadString(string s, ref int i)
        {
            if (Peek(s, i) == '"') i++;
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();
                if (c != '\\' || i >= s.Length) { sb.Append(c); continue; }
                char e = s[i++];
                switch (e)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 <= s.Length)
                        {
                            sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                            i += 4;
                        }
                        break;
                    default: sb.Append(e); break;
                }
            }
            return sb.ToString();
        }

        private static char Peek(string s, int i) => i < s.Length ? s[i] : '\0';

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length)
            {
                if (char.IsWhiteSpace(s[i]) || s[i] == '\uFEFF') i++;
                else if (s[i] == '/' && Peek(s, i + 1) == '/') while (i < s.Length && s[i] != '\n') i++;
                else if (s[i] == '/' && Peek(s, i + 1) == '*')
                {
                    int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? s.Length : end + 2;
                }
                else break;
            }
        }
    }
}
