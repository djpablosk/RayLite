using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RayLite.Services;

public sealed class FrecencyRecord
{
    public int Count { get; set; }

    /// <summary>Unix time (seconds, UTC) of the most recent launch.</summary>
    public long LastUsed { get; set; }
}

public sealed class FrecencyFile
{
    public int Version { get; set; } = 1;
    public Dictionary<string, FrecencyRecord> Items { get; set; } = new();
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(FrecencyFile))]
internal partial class FrecencyJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Launch counts and last-used times per item (keyed by Path / AUMID / command id), stored in %APPDATA%\RayLite\frecency.json.
/// Writes are debounced and run on a thread-pool thread, so launching never waits on the disk.
/// </summary>
public sealed class FrecencyStore
{
    private const int MaxItems = 500;
    private const int MaxBoost = 200;          // ceiling added to a search score (match tiers are at most 1000 apart)
    private const double BoostScale = 50;      // boost = frecency * BoostScale
    private const int DebounceMilliseconds = 1500;

    private readonly Dictionary<string, FrecencyRecord> _items;
    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private bool _saveQueued;

    private FrecencyStore(Dictionary<string, FrecencyRecord> items) => _items = items;

    public static string FilePath => Path.Combine(SettingsService.FolderPath, "frecency.json");

    public static FrecencyStore Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                using FileStream stream = File.OpenRead(FilePath);
                FrecencyFile? file = JsonSerializer.Deserialize(stream, FrecencyJsonContext.Default.FrecencyFile);
                if (file?.Items != null) return new FrecencyStore(file.Items);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            App.LogError(ex);
        }

        return new FrecencyStore(new Dictionary<string, FrecencyRecord>());
    }

    /// <summary>Counts one launch of <paramref name="key"/> and schedules a debounced save.</summary>
    public void Record(string key)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out FrecencyRecord? record))
            {
                if (_items.Count >= MaxItems) EvictLeastUseful(now);
                record = new FrecencyRecord();
                _items[key] = record;
            }

            record.Count++;
            record.LastUsed = now;
        }

        ScheduleSave();
    }

    /// <summary>Score bonus for an item (0 when it has never been launched). Cheap: one lookup under a short lock.</summary>
    public int BoostFor(string key)
    {
        int count;
        long lastUsed;
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out FrecencyRecord? record)) return 0;
            count = record.Count;
            lastUsed = record.LastUsed;
        }

        double frecency = Score(count, lastUsed, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return (int)Math.Min(MaxBoost, frecency * BoostScale);
    }

    /// <summary>Writes pending data synchronously (called on exit).</summary>
    public void Flush() => WriteToDisk();

    /// <summary>Frequency (log-scaled, so 50 launches are not 50x a single launch) decayed by age with a 14-day half-life-style curve.</summary>
    private static double Score(int count, long lastUsed, long now)
    {
        double ageDays = Math.Max(0, now - lastUsed) / 86400.0;
        return Math.Log2(1 + count) / (1 + ageDays / 14.0);
    }

    private void EvictLeastUseful(long now)
    {
        string? worst = null;
        double worstScore = double.MaxValue;
        foreach (KeyValuePair<string, FrecencyRecord> pair in _items)
        {
            double score = Score(pair.Value.Count, pair.Value.LastUsed, now);
            if (score < worstScore)
            {
                worstScore = score;
                worst = pair.Key;
            }
        }

        if (worst != null) _items.Remove(worst);
    }

    private void ScheduleSave()
    {
        lock (_gate)
        {
            if (_saveQueued) return;
            _saveQueued = true;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(DebounceMilliseconds).ConfigureAwait(false);
            lock (_gate) _saveQueued = false;
            WriteToDisk();
        });
    }

    private void WriteToDisk()
    {
        var file = new FrecencyFile();
        lock (_gate)
        {
            foreach (KeyValuePair<string, FrecencyRecord> pair in _items)
                file.Items[pair.Key] = new FrecencyRecord { Count = pair.Value.Count, LastUsed = pair.Value.LastUsed };
        }

        try
        {
            lock (_ioGate)
            {
                Directory.CreateDirectory(SettingsService.FolderPath);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(file, FrecencyJsonContext.Default.FrecencyFile));
                File.Move(temp, FilePath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.LogError(ex);
        }
    }
}
