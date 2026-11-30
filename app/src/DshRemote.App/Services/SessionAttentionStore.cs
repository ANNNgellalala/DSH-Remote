using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using DshRemote.Core;

namespace DshRemote.App.Services;

/// <summary>
/// Persists <see cref="SessionAttentionRecord"/> per session, so "finished, unread" survives an app
/// restart. Deliberately a separate document from the session-list cache: the list cache mirrors a server
/// projection and is overwritten on every refresh, while this is the user's own reading state.
/// <para>
/// Layout: <c>&lt;StateDirectory&gt;/cache/attention.&lt;desktopKey&gt;.json.gz</c> — gzip, atomic write,
/// best effort. A missing or corrupt document is a miss, never an error.
/// </para>
/// </summary>
public sealed class SessionAttentionStore
{
    public const int SchemaVersion = 1;

    /// <summary>Rows kept beyond the live list (oldest observations are dropped first).</summary>
    public const int MaxRecords = 200;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionAttentionRecord> _records = new(StringComparer.Ordinal);

    public SessionAttentionStore(string rootDirectory, string desktopKey)
    {
        RootDirectory = rootDirectory;
        DesktopKey = desktopKey;
    }

    public string RootDirectory { get; }

    public string DesktopKey { get; }

    public string Path { get; private set; } = string.Empty;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _records.Count;
            }
        }
    }

    /// <summary>Builds a store for a pairing; <c>null</c> when no pairing is known (demo mode).</summary>
    public static SessionAttentionStore? ForPairing(DshPairingInfo? pairing, string? rootOverride = null)
    {
        if (pairing is null)
        {
            return null;
        }

        try
        {
            var root = System.IO.Path.Combine(
                string.IsNullOrWhiteSpace(rootOverride) ? AppHost.StateDirectory : rootOverride,
                "cache");
            return new SessionAttentionStore(root, SessionCacheStore.KeyFor(pairing));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[attention] cannot create store: {ex.Message}");
            return null;
        }
    }

    /// <summary>Loads the document into memory. Returns false when there is nothing usable to load.</summary>
    public bool Load()
    {
        var path = System.IO.Path.Combine(RootDirectory, $"attention.{DesktopKey}.json.gz");
        lock (_gate)
        {
            Path = path;
            _records.Clear();
            var document = ReadGzipJson<SessionAttentionFile>(path);
            if (document is null || document.Version <= 0 || document.Version > SchemaVersion ||
                !string.Equals(document.DesktopKey, DesktopKey, StringComparison.Ordinal))
            {
                return false;
            }

            foreach (var (sessionId, record) in document.Items)
            {
                if (!string.IsNullOrWhiteSpace(sessionId) && record is not null)
                {
                    _records[sessionId] = record;
                }
            }

            return _records.Count > 0;
        }
    }

    public SessionAttentionRecord? Get(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_gate)
        {
            return _records.TryGetValue(sessionId!, out var record) ? record : null;
        }
    }

    public bool TryGet(string? sessionId, out SessionAttentionRecord record)
    {
        var found = Get(sessionId);
        if (found is null)
        {
            record = default!;
            return false;
        }

        record = found;
        return true;
    }

    public void Put(string sessionId, SessionAttentionRecord record)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || record is null)
        {
            return;
        }

        lock (_gate)
        {
            _records[sessionId] = record;
        }
    }

    /// <summary>
    /// Drops records for sessions the list no longer shows (deleted / archived) and caps the document.
    /// Called after a successful list refresh so the file cannot grow forever.
    /// </summary>
    public void Retain(IReadOnlyCollection<string> liveSessionIds)
    {
        lock (_gate)
        {
            foreach (var sessionId in _records.Keys.Where(id => !liveSessionIds.Contains(id)).ToList())
            {
                _records.Remove(sessionId);
            }

            if (_records.Count <= MaxRecords)
            {
                return;
            }

            foreach (var sessionId in _records
                         .OrderByDescending(pair => pair.Value.LastSeenUpdatedAt)
                         .Skip(MaxRecords)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                _records.Remove(sessionId);
            }
        }
    }

    /// <summary>Writes the document; failures are swallowed (reading state must never break the list).</summary>
    public void Save()
    {
        try
        {
            SessionAttentionFile document;
            lock (_gate)
            {
                document = new SessionAttentionFile
                {
                    Version = SchemaVersion,
                    DesktopKey = DesktopKey,
                    SavedAt = DateTimeOffset.Now,
                    Items = _records.ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value.Clone(),
                        StringComparer.Ordinal)
                };
            }

            var path = System.IO.Path.Combine(RootDirectory, $"attention.{DesktopKey}.json.gz");
            lock (_gate)
            {
                Path = path;
            }

            WriteGzipJson(path, document);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[attention] save failed: {ex.Message}");
        }
    }

    private static T? ReadGzipJson<T>(string path) where T : class
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var file = File.OpenRead(path);
            using var gzip = new GZipStream(file, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(gzip, JsonOptions);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[attention] read {System.IO.Path.GetFileName(path)} failed: {ex.Message}");
            return null;
        }
    }

    private void WriteGzipJson<T>(string path, T value)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path) ?? RootDirectory);
            using var buffer = new MemoryStream();
            using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            {
                JsonSerializer.Serialize(gzip, value, JsonOptions);
            }

            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(tmp, buffer.ToArray());
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try
                    {
                        File.Delete(tmp);
                    }
                    catch
                    {
                        // ignored
                    }
                }
            }
        }
    }
}

/// <summary>On-disk shape of the attention document (schema <see cref="SessionAttentionStore.SchemaVersion"/>).</summary>
public sealed class SessionAttentionFile
{
    public int Version { get; set; }

    public string DesktopKey { get; set; } = string.Empty;

    public DateTimeOffset SavedAt { get; set; }

    public Dictionary<string, SessionAttentionRecord> Items { get; set; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}
