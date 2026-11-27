using System.Text.Json;
using System.Text.Json.Nodes;

namespace Signet.Services;

/// <summary>
/// Windows stand-in for Foundation's <c>UserDefaults</c>, so ported code reads the same: a small JSON
/// object in <c>%LOCALAPPDATA%\Signet\preferences.json</c>. Holds only app preferences (wallet and
/// backup directories, appearance, …), never wallet data. Tests pass their own file, as upstream
/// tests use a fresh <c>UserDefaults(suiteName:)</c>.
/// </summary>
public sealed class UserDefaults
{
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Signet", "preferences.json");

    public static UserDefaults Standard { get; } = new(DefaultPath);

    public string FilePath { get; }
    private readonly Lock gate = new();
    private readonly JsonObject values;

    public UserDefaults(string filePath)
    {
        FilePath = filePath;
        try { values = JsonNode.Parse(File.ReadAllText(filePath)) as JsonObject ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { values = []; }
    }

    /// <summary>
    /// Whether this process is the unit-test host (upstream <c>SignetApp.isTestHost</c>): it shares the
    /// app's <c>Standard</c> preferences, so settings that would change what tests expect (the Layer 2
    /// branding) ignore them under it.
    /// </summary>
    public static bool IsTestHost { get; } =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name?.EndsWith(".Tests", StringComparison.Ordinal) == true;

    /// <summary>A throwaway store in the temp folder, for tests.</summary>
    public static UserDefaults Temporary() =>
        new(Path.Combine(Path.GetTempPath(), $"signet-defaults-{Guid.NewGuid():N}.json"));

    public object? Object(string key)
    {
        lock (gate) return values[key]?.DeepClone();
    }

    public string? String(string key)
    {
        lock (gate) return values[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>0 when missing or not a number, like <c>integer(forKey:)</c>.</summary>
    public int Integer(string key)
    {
        lock (gate) return values[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
    }

    public bool Bool(string key)
    {
        lock (gate) return values[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    public void Set(string key, string value) => Store(key, JsonValue.Create(value));
    public void Set(string key, int value) => Store(key, JsonValue.Create(value));
    public void Set(string key, bool value) => Store(key, JsonValue.Create(value));

    public void Set(string key, IEnumerable<string> value) => Store(key, new JsonArray([.. value.Select(s => (JsonNode?)JsonValue.Create(s))]));

    /// <summary>The strings stored under <c>key</c>, or null when it is not an array of strings, like <c>stringArray(forKey:)</c>.</summary>
    public IReadOnlyList<string>? StringArray(string key)
    {
        lock (gate)
        {
            if (values[key] is not JsonArray array) return null;
            var strings = new List<string>();
            foreach (var item in array)
            {
                if (item is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
                strings.Add(s);
            }
            return strings;
        }
    }

    public void RemoveObject(string key) => Store(key, null);

    private void Store(string key, JsonNode? value)
    {
        lock (gate)
        {
            if (value is null) values.Remove(key);
            else values[key] = value;
            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                AtomicFile.WriteAllText(FilePath, values.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"Signet: could not save preferences: {e.Message}");
            }
        }
    }
}

/// <summary>Path helpers standing in for <c>NSString.expandingTildeInPath</c> and <c>URL.standardizedFileURL</c>.</summary>
public static class PathUtility
{
    /// <summary>Expands a leading <c>~</c> to the user profile.</summary>
    public static string ExpandTilde(string path)
    {
        if (path == "~") return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/") || path.StartsWith("~\\"))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..]);
        return path;
    }

    /// <summary>Absolute, with <c>.</c>/<c>..</c> resolved and no trailing separator.</summary>
    public static string Standardized(string path)
    {
        var full = Path.GetFullPath(ExpandTilde(path));
        var root = Path.GetPathRoot(full) ?? "";
        return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
    }

    /// <summary>
    /// <c>path</c> standardized with every link or junction along it followed (upstream
    /// <c>resolvingSymlinksInPath()</c>), so two spellings of the same folder compare equal.
    /// A part that cannot be read is left as it is.
    /// </summary>
    public static string RealPath(string path)
    {
        var full = Standardized(path);
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target) current = Standardized(target.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return current;
    }

    /// <summary>Windows paths are case-insensitive.</summary>
    public static bool SamePath(string a, string b) =>
        string.Equals(Standardized(a), Standardized(b), StringComparison.OrdinalIgnoreCase);
}
