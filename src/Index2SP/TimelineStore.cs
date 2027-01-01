using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace Index2SP;

/// <summary>One thing Index2SP did (or tried to do) for a webhook.</summary>
/// <param name="State">"ok", "queued" or "failed".</param>
/// <param name="Details">Extra facts such as project, tags and due date; null when there are none.</param>
public sealed record TimelineAction(string Kind, string Text, string State, List<TimelineDetail>? Details = null);

/// <param name="Value">Plain text, or an ISO date ("2026-01-31") or date-time, which the page shows in the viewer's format.</param>
public sealed record TimelineDetail(string Label, string Value)
{
    public static string Date(DateTimeOffset at, bool allDay) => 
        at.ToString(allDay ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}

/// <summary>One webhook and everything it led to.</summary>
public sealed class TimelineEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    public string? Client { get; set; }
    public string? Transcription { get; set; }
    public bool HasAudio { get; set; }
    public long? AudioBytes { get; set; }
    /// <summary>File name of the kept recording, in the store's recordings folder.</summary>
    public string? Recording { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>The Home Assistant zone it was recorded in, as named at the time.</summary>
    public string? Place { get; set; }
    /// <summary>Transcribed here by Whisper, rather than by the device.</summary>
    public bool Whisper { get; set; }
    /// <summary>The AI that sorted the note, e.g. "Claude (claude-haiku-4-5)".</summary>
    public string? SortedBy { get; set; }
    /// <summary>AI sorting was on but didn't work, so the note was filed with the default settings.</summary>
    public bool SortingFailed { get; set; }
    public bool Failed { get; set; }
    /// <summary>For a webhook that was turned away: how many times in the hour it covers. 0 for any other entry.</summary>
    public int Rejected { get; set; }
    public DateTimeOffset? LastAt { get; set; }
    public long DurationMs { get; set; }
    public List<TimelineAction> Actions { get; set; } = new();

    public void Add(string kind, string text, string state, params (string Label, string? Value)[] details)
    {
        var known = details.Where(d => !string.IsNullOrWhiteSpace(d.Value)).Select(d => new TimelineDetail(d.Label, d.Value!)).ToList();
        lock (Actions) Actions.Add(new TimelineAction(kind, text, state, known.Count > 0 ? known : null));
    }

    /// <summary>Names for the project and tag ids a task carries, filled in while it's being sorted.</summary>
    internal Dictionary<string, string> Names { get; } = new();

    /// <summary>A copy with one action swapped; entries already handed out to readers never change.</summary>
    internal TimelineEntry Replacing(TimelineAction old, TimelineAction now)
    {
        var copy = (TimelineEntry)MemberwiseClone();
        copy.Actions = Actions.Select(a => ReferenceEquals(a, old) ? now : a).ToList();
        return copy;
    }

    internal TimelineEntry WithoutRecording()
    {
        var copy = (TimelineEntry)MemberwiseClone();
        copy.Recording = null;
        return copy;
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

    /// <summary>Rejected webhooks have their own limit, so junk from the internet can't push out real history.</summary>
    internal const int MaxRejected = 500;
    private static readonly TimeSpan RejectedWindow = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _path;
    private readonly string _recordings;
    private readonly Logger _log;
    private readonly object _gate = new();
    private readonly List<TimelineEntry> _entries = new();   // oldest first
    private long _lastId;

    /// <summary>Goes up when an existing entry changes, so an open page knows to reload.</summary>
    public int Revision { get; private set; }

    /// <summary>Raised when an entry is added or updated. Raised inside the store's lock, so handlers
    /// must only signal and return.</summary>
    public event Action? Changed;

    private long _changes;
    /// <summary>How many times <see cref="Changed"/> was raised, so a page can tell whether it missed one.</summary>
    public long Changes => Interlocked.Read(ref _changes);

    /// <summary>The shortest time between two announcements of repeated rejections. Anyone can send
    /// those at any rate, and each announcement makes every open page reload.</summary>
    internal TimeSpan RejectedPause { get; set; } = TimeSpan.FromSeconds(5);
    private long? _rejectedRaisedAt;
    private bool _rejectedWaiting;

    /// <summary>Announces a rejection now, or at the end of the pause together with any others. Called inside the lock.</summary>
    private void RaiseRejected()
    {
        if (_rejectedWaiting) return;
        var left = _rejectedRaisedAt is { } at ? RejectedPause - TimeSpan.FromMilliseconds(Environment.TickCount64 - at) : TimeSpan.Zero;
        if (left <= TimeSpan.Zero)
        {
            _rejectedRaisedAt = Environment.TickCount64;
            RaiseChanged();
            return;
        }
        _rejectedWaiting = true;
        _ = Task.Delay(left).ContinueWith(_ =>
        {
            lock (_gate)
            {
                _rejectedWaiting = false;
                _rejectedRaisedAt = Environment.TickCount64;
                RaiseChanged();
            }
        }, TaskScheduler.Default);
    }

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _changes);
        Changed?.Invoke();
    }

    public TimelineStore(string stateDir, Logger log)
    {
        _path = Path.Combine(stateDir, "timeline.jsonl");
        _recordings = Path.Combine(stateDir, "recordings");
        _log = log;
        Load();
    }

    /// <summary>Keeps a recording for as long as the entry it's then named in. Returns its file name,
    /// or null when it couldn't be saved; never throws, as the note matters more.</summary>
    public async Task<string?> SaveRecordingAsync(IFormFile audio)
    {
        if (audio.Length == 0) return null;
        try
        {
            using var bytes = new MemoryStream();
            await audio.CopyToAsync(bytes);
            // Only the type comes from the sender, and only one of a few known ones.
            var type = Path.GetExtension(WhisperAsrClient.DetectAudioMetadata(bytes.GetBuffer().AsSpan(0, (int)bytes.Length), audio.FileName).FileName);
            var name = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}{type.ToLowerInvariant()}";
            Directory.CreateDirectory(_recordings);
            await File.WriteAllBytesAsync(Path.Combine(_recordings, name), bytes.ToArray());
            return name;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Could not keep a recording: {ex.Message}");
            return null;
        }
    }

    /// <summary>The path and media type of an entry's recording, or null when there isn't one.</summary>
    public (string Path, string MediaType)? FindRecording(long id)
    {
        string? name;
        lock (_gate) name = _entries.Find(e => e.Id == id)?.Recording;
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name)) return null;
        var path = Path.Combine(_recordings, name);
        if (!File.Exists(path)) return null;
        var type = WhisperAsrClient.DetectAudioMetadata(default, name).MediaType;
        return (path, type == "audio/m4a" ? "audio/mp4" : type); // browsers only know the registered name
    }

    /// <summary>Deletes an entry and its recording, or only the recording. False when there's nothing to
    /// delete; throws when the files can't be changed, so nobody is told something is gone when it isn't.</summary>
    public bool Delete(long id, bool recordingOnly)
    {
        lock (_gate)
        {
            var at = _entries.FindIndex(e => e.Id == id);
            if (at < 0) return false;
            var entry = _entries[at];
            if (recordingOnly && entry.Recording is null) return false;

            if (entry.Recording is { Length: > 0 } name && name == Path.GetFileName(name) && Path.Combine(_recordings, name) is var path && File.Exists(path))
                File.Delete(path);

            if (recordingOnly) _entries[at] = entry.WithoutRecording();
            else _entries.RemoveAt(at);
            try { Rewrite(); }
            catch
            {
                if (recordingOnly) _entries[at] = entry;
                else _entries.Insert(at, entry);
                throw;
            }
            Revision++;
            RaiseChanged();
            return true;
        }
    }

    private void DeleteRecordings(List<string> names)
    {
        foreach (var name in names.Where(n => n == Path.GetFileName(n)))
        {
            try { File.Delete(Path.Combine(_recordings, name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Could not delete an old recording: {ex.Message}");
            }
        }
    }

    public void Add(TimelineEntry entry, int retentionDays)
    {
        var expired = new List<string>();
        bool Expire(TimelineEntry e)
        {
            if (e.Recording is { Length: > 0 } name) expired.Add(name);
            return true;
        }

        lock (_gate)
        {
            entry.Id = ++_lastId;
            _entries.Add(entry);
            try
            {
                var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(retentionDays);
                // Trimmed in batches, so a full history isn't rewritten for every webhook.
                var excess = _entries.Count > MaxEntries + 500 ? _entries.Count - MaxEntries : 0;
                var removed = _entries.RemoveAll(e => e.At < cutoff && Expire(e));
                if (entry.Rejected > 0 && _entries.Count(e => e.Rejected > 0) is var rejected && rejected > MaxRejected + 50)
                {
                    var surplus = _entries.Where(e => e.Rejected > 0).Take(rejected - MaxRejected).ToHashSet();
                    removed += _entries.RemoveAll(surplus.Contains);
                }
                excess = Math.Min(Math.Max(0, excess - removed), _entries.Count);
                _entries.Take(excess).ToList().ForEach(e => Expire(e));
                _entries.RemoveRange(0, excess);

                if (removed + excess > 0)
                {
                    Rewrite();
                    DeleteRecordings(expired);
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
            if (entry.Rejected > 0) RaiseRejected();
            else RaiseChanged();
        }
    }

    /// <summary>Records a webhook that was turned away. Repeats with the same reason within an hour
    /// share one entry, because anyone who finds the webhook address can send any number of them.</summary>
    public void AddRejected(string reason, int retentionDays, DateTimeOffset now, params (string Label, string? Value)[] details)
    {
        var entry = new TimelineEntry { At = now, LastAt = now, Failed = true, Rejected = 1 };
        entry.Add("rejected", reason, "failed", details);
        lock (_gate)
        {
            var at = _entries.FindLastIndex(e => e.Rejected > 0 && e.At > now - RejectedWindow && e.Actions[0].Text == reason);
            if (at < 0)
            {
                Add(entry, retentionDays);
                return;
            }

            entry.Id = _entries[at].Id;
            entry.At = _entries[at].At;
            entry.Rejected = _entries[at].Rejected + 1;
            _entries[at] = entry;
            Revision++;
            RaiseRejected();
            // Saved at 2, 4, 8… so a flood costs a handful of writes; loading keeps the last line per id.
            if (!System.Numerics.BitOperations.IsPow2(entry.Rejected)) return;
            try { File.AppendAllText(_path, JsonSerializer.Serialize(entry, Json) + "\n"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Warn($"Could not update the timeline: {ex.Message}");
            }
        }
    }

    /// <summary>Records how a queued task ended: delivered by a retry, or given up on with an
    /// <paramref name="error"/>. Retries go oldest first, so the oldest match is the one.</summary>
    public void ResolveQueued(string title, string? error = null)
    {
        lock (_gate)
        {
            foreach (var entry in _entries)
            {
                if (entry.Actions.FirstOrDefault(a => a.State == "queued" && a.Text == title) is not { } queued) continue;
                var details = new List<TimelineDetail>(queued.Details ?? new())
                {
                    new(error is null ? "Delivered" : "Gave up", TimelineDetail.Date(DateTimeOffset.UtcNow, allDay: false)),
                };
                _entries[_entries.IndexOf(entry)] = entry.Replacing(queued, queued with
                {
                    State = error is null ? "ok" : "failed", Text = error is null ? title : $"{title} ({error})", Details = details,
                });
                Revision++;
                RaiseChanged();
                try { Rewrite(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Warn($"Could not update the timeline: {ex.Message}");
                }
                return;
            }
        }
    }

    private void Rewrite()
    {
        var tmp = _path + ".tmp";
        File.WriteAllLines(tmp, _entries.Select(e => JsonSerializer.Serialize(e, Json)));
        File.Move(tmp, _path, overwrite: true);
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
        e.Place?.Contains(search, StringComparison.OrdinalIgnoreCase) == true ||
        e.Actions.Any(a => a.Text.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            a.Details?.Any(d => d.Value.Contains(search, StringComparison.OrdinalIgnoreCase)) == true);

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
                    if (JsonSerializer.Deserialize<TimelineEntry>(line, Json) is not { Actions: not null } entry) continue;
                    var earlier = entry.Rejected > 1 ? _entries.FindLastIndex(e => e.Id == entry.Id) : -1;
                    if (earlier >= 0) _entries[earlier] = entry;
                    else _entries.Add(entry);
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
