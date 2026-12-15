using System.Text.Json;
using System.Text.Json.Serialization;

namespace Index2SP;

/// <summary>One thing Index2SP did (or tried to do) for a webhook.</summary>
/// <param name="State">"ok", "queued" or "failed".</param>
public sealed record TimelineAction(string Kind, string Text, string State);

/// <summary>One webhook and everything it led to.</summary>
public sealed class TimelineEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public string? Client { get; set; }
    public string? Transcription { get; set; }
    public bool HasAudio { get; set; }
    public bool Failed { get; set; }
    public long DurationMs { get; set; }
    public List<TimelineAction> Actions { get; set; } = new();

    public void Add(string kind, string text, string state)
    {
        lock (Actions) Actions.Add(new TimelineAction(kind, text, state));
    }

    [JsonIgnore]
    public bool HasFailure => Failed || Actions.Any(a => a.State == "failed");
}

/// <summary>
/// History of handled webhooks for the timeline page: one JSON object per line in timeline.jsonl,
/// with the same entries held in memory for searching.
/// </summary>
public sealed class TimelineStore
{
    public const int MaxEntries = 5000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _path;
    private readonly Logger _log;
    private readonly object _gate = new();
    private readonly List<TimelineEntry> _entries = new();   // oldest first
    private long _lastId;

    public TimelineStore(string stateDir, Logger log)
    {
        _path = Path.Combine(stateDir, "timeline.jsonl");
        _log = log;
        Load();
    }

    public void Add(TimelineEntry entry, int retentionDays)
    {
        lock (_gate)
        {
            entry.Id = ++_lastId;
            _entries.Add(entry);
            try
            {
                var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(retentionDays);
                // Trimmed in batches, so a full history isn't rewritten for every webhook.
                var excess = _entries.Count > MaxEntries + 500 ? _entries.Count - MaxEntries : 0;
                var removed = _entries.RemoveAll(e => e.At < cutoff);
                excess = Math.Min(Math.Max(0, excess - removed), _entries.Count);
                _entries.RemoveRange(0, excess);

                if (removed + excess > 0)
                {
                    var tmp = _path + ".tmp";
                    File.WriteAllLines(tmp, _entries.Select(e => JsonSerializer.Serialize(e, Json)));
                    File.Move(tmp, _path, overwrite: true);
                }
                else
                {
                    File.AppendAllText(_path, JsonSerializer.Serialize(entry, Json) + "\n");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Could not save timeline entry: {ex.Message}");
            }
        }
    }

    /// <summary>Newest first. <paramref name="before"/> pages back through older entries;
    /// <paramref name="after"/> picks up what arrived since. <paramref name="kind"/> is an action
    /// kind, or "failed" for anything that went wrong.</summary>
    public (List<TimelineEntry> Entries, bool More) Query(string? search, string? kind, long? before, long? after, int limit)
    {
        lock (_gate)
        {
            var found = Enumerable.Reverse(_entries)
                .Where(e => (before is null || e.Id < before) && (after is null || e.Id > after))
                .Where(e => string.IsNullOrEmpty(kind) || (kind == "failed" ? e.HasFailure : e.Actions.Any(a => a.Kind == kind)))
                .Where(e => string.IsNullOrWhiteSpace(search) || Matches(e, search.Trim()))
                .Take(limit + 1).ToList();
            return (found.Take(limit).ToList(), found.Count > limit);
        }
    }

    private static bool Matches(TimelineEntry e, string search) =>
        e.Transcription?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
        e.Actions.Any(a => a.Text.Contains(search, StringComparison.OrdinalIgnoreCase));

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            foreach (var line in File.ReadLines(_path))
            {
                // A crash mid-write can leave a partial line; the rest of the history is still good.
                try
                {
                    if (JsonSerializer.Deserialize<TimelineEntry>(line, Json) is { Actions: not null } entry) _entries.Add(entry);
                }
                catch (JsonException) { }
            }
            _lastId = _entries.Count == 0 ? 0 : _entries.Max(e => e.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Could not load the timeline: {ex.Message}");
        }
    }
}
