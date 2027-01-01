using System.Text.Json;

namespace Index2SP;

/// <summary>A timer as shown on the timeline page.</summary>
/// <param name="LeftMs">Time left rather than an end time, so a viewer's clock doesn't have to match.</param>
public sealed record TimerStatus(string Id, string Title, long DurationMs, long LeftMs, bool Paused);

/// <summary>
/// Spoken countdown timers. Each one announces the time left when half and a quarter of it remain,
/// and again when it's done. Kept on disk, so timers carry on across an app restart; times are
/// wall-clock, so they also stay right across a suspend.
/// </summary>
public sealed class TimerManager : IDisposable
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(7);

    /// <summary>Half/quarter announcements with less than this left are skipped — by the time they
    /// were spoken the timer would be done.</summary>
    private static readonly TimeSpan MinAnnounced = TimeSpan.FromSeconds(10);

    internal sealed class Entry
    {
        public string Name { get; set; } = "";
        /// <summary>2+ when an earlier timer already has this name.</summary>
        public int Number { get; set; } = 1;
        public TimeSpan Duration { get; set; }
        public DateTimeOffset EndsAt { get; set; }
        /// <summary>Time left when paused; null while running.</summary>
        public TimeSpan? PausedWith { get; set; }
        public bool HalfDone { get; set; }
        public bool QuarterDone { get; set; }

        internal DateTimeOffset LastLogged;

        internal string Key => Number > 1 ? $"{Name} {Number}" : Name;
        internal string Title => Number > 1 ? $"{Name} timer {Number}" : $"{Name} timer";
        internal TimeSpan Left(DateTimeOffset now) => PausedWith ?? (EndsAt > now ? EndsAt - now : TimeSpan.Zero);
    }

    private readonly string _path;
    private readonly Logger _log;
    private readonly Func<string, Task> _announce;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly List<Entry> _timers = new();
    private Timer? _ticker;

    /// <summary>Raised whenever a timer is set, paused, resumed, stopped or finishes. Raised inside
    /// the timer lock, so handlers must only signal and return.</summary>
    public event Action? Changed;

    private long _changes;
    /// <summary>How many times <see cref="Changed"/> was raised, so a page can tell whether it missed one.</summary>
    public long Changes => Interlocked.Read(ref _changes);

    private void RaiseChanged()
    {
        Interlocked.Increment(ref _changes);
        Changed?.Invoke();
    }

    public TimerManager(string stateDir, Logger log, Func<string, Task> announce, Func<DateTimeOffset>? now = null)
    {
        _path = Path.Combine(stateDir, "timers.json");
        _log = log;
        _announce = announce;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    public void Start() => _ticker ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

    /// <summary>Every timer that's running or paused, soonest first.</summary>
    public List<TimerStatus> Snapshot()
    {
        lock (_gate)
        {
            var now = _now();
            return _timers.OrderBy(t => t.Left(now)).Select(t => new TimerStatus(t.Key, Capitalize(t.Title),
                (long)t.Duration.TotalMilliseconds, (long)t.Left(now).TotalMilliseconds, t.PausedWith is not null)).ToList();
        }
    }

    /// <summary>"Pasta timer: 4 minutes left" for each timer, soonest first — added to a status reply.</summary>
    public List<string> StatusLines()
    {
        lock (_gate)
        {
            var now = _now();
            return _timers.OrderBy(t => t.Left(now)).Select(t =>
                $"{Capitalize(t.Title)}: {TimerCommand.Describe(t.Left(now))} left{(t.PausedWith is null ? "" : ", paused")}").ToList();
        }
    }

    /// <summary>Starts a timer from the timeline page. Like <see cref="Control(string, TimerAction)"/> this is
    /// only logged, not announced: whoever pressed the button can see it worked.</summary>
    public bool Create(string? name, TimeSpan duration)
    {
        if (duration < TimeSpan.FromSeconds(1) || duration > MaxDuration) return false;
        lock (_gate)
        {
            _log.Info($"Timer: {Set(new TimerCommand(TimerAction.Set, TimerCommand.CleanName(name), duration), _now())} (from the timeline page)");
            Save();
        }
        return true;
    }

    /// <summary>Stops, pauses or resumes exactly the timer with this <see cref="TimerStatus.Id"/>;
    /// false if it's gone.</summary>
    public bool Control(string? id, TimerAction action)
    {
        lock (_gate)
        {
            if (_timers.FirstOrDefault(t => t.Key == id) is not { } timer) return false;
            _log.Info($"Timer: {Control(timer, action, _now())} (from the timeline page)");
            Save();
            return true;
        }
    }

    /// <summary>Carries out a spoken timer request and announces the outcome. Returns what was
    /// announced, or null when the text isn't a timer request.</summary>
    public string? TryHandle(string? transcription)
    {
        if (TimerCommand.Parse(transcription) is not { } command) return null;

        string? reply;
        lock (_gate)
        {
            reply = Execute(command);
            if (reply is not null && command.Action != TimerAction.Query) Save();
        }
        if (reply is not null) Announce(reply);
        return reply;
    }

    private string? Execute(TimerCommand command)
    {
        var now = _now();
        if (command.Action == TimerAction.Set) return Set(command, now);

        if (command.Name.Length == 0 && _timers.Count == 0) return "No timers are running";

        var matches = Find(command.Name);
        if (matches.Count == 0) return command.Certain ? $"There is no {command.Name} timer" : null;

        if (command.Action == TimerAction.Query)
            return string.Join(". ", matches.OrderBy(t => t.Left(now)).Select(t => Remaining(t, now)));

        // Never guess which one to stop or pause.
        if (matches.Count > 1 && !command.All)
            return $"Which timer? There are {matches.Count}: {string.Join(", ", matches.Select(t => t.Key))}";

        return string.Join(". ", matches.Select(t => Control(t, command.Action, now)));
    }

    private string Set(TimerCommand command, DateTimeOffset now)
    {
        if (command.Duration is not { } duration) return "Timer not set, I didn't catch how long";
        if (duration < TimeSpan.FromSeconds(1) || duration > MaxDuration) return "Timer not set, it has to be between 1 second and 7 days";

        var name = command.Name.Length > 0 ? command.Name : TimerCommand.LengthLabel(duration);
        var number = 1;
        while (_timers.Any(t => t.Name == name && t.Number == number)) number++;

        var timer = new Entry
        {
            Name = name, Number = number, Duration = duration, EndsAt = now + duration, LastLogged = now,
            HalfDone = duration / 2 < MinAnnounced, QuarterDone = duration / 4 < MinAnnounced,
        };
        _timers.Add(timer);
        return command.Name.Length > 0
            ? $"{Capitalize(timer.Title)} set for {TimerCommand.Describe(duration)}"
            : $"{Capitalize(timer.Title)} set";
    }

    private string Control(Entry timer, TimerAction action, DateTimeOffset now)
    {
        var left = timer.Left(now);
        switch (action)
        {
            case TimerAction.Stop:
                _timers.Remove(timer);
                return $"{Capitalize(timer.Title)} stopped with {TimerCommand.Describe(left)} left";
            case TimerAction.Pause when timer.PausedWith is null:
                timer.PausedWith = left;
                return $"{Capitalize(timer.Title)} paused with {TimerCommand.Describe(left)} left";
            case TimerAction.Resume when timer.PausedWith is not null:
                timer.PausedWith = null;
                timer.EndsAt = now + left;
                timer.LastLogged = now;
                return $"{Capitalize(timer.Title)} resumed with {TimerCommand.Describe(left)} left";
            default:
                return $"{Capitalize(timer.Title)} is already {(timer.PausedWith is null ? "running" : "paused")} with {TimerCommand.Describe(left)} left";
        }
    }

    /// <summary>Exact name first; otherwise every timer whose name contains all the words given.</summary>
    private List<Entry> Find(string name)
    {
        if (name.Length == 0) return _timers.ToList();
        var exact = _timers.Where(t => t.Key == name).ToList();
        if (exact.Count > 0) return exact;
        var words = name.Split(' ');
        return _timers.Where(t => words.All(t.Key.Split(' ').Contains)).ToList();
    }

    /// <summary>Announces whatever came due since the last call. Runs every second.</summary>
    internal void Tick()
    {
        var due = new List<string>();
        lock (_gate)
        {
            var now = _now();
            foreach (var timer in _timers.Where(t => t.PausedWith is null).ToList())
            {
                var left = timer.Left(now);
                if (left == TimeSpan.Zero)
                {
                    _timers.Remove(timer);
                    var late = now - timer.EndsAt;
                    due.Add(late < TimeSpan.FromMinutes(1)
                        ? $"{Capitalize(timer.Title)} is done"
                        : $"{Capitalize(timer.Title)} finished {TimerCommand.Describe(TimeSpan.FromMinutes(Math.Floor(late.TotalMinutes)))} ago");
                    continue;
                }

                // After a suspend both can be overdue at once — only the current time left is worth saying.
                var half = !timer.HalfDone && left <= timer.Duration / 2;
                var quarter = !timer.QuarterDone && left <= timer.Duration / 4;
                if (half || quarter)
                {
                    timer.HalfDone = true;
                    timer.QuarterDone |= quarter;
                    // The tick lands up to a second late; say "5 minutes", not "4 minutes 59 seconds".
                    var mark = timer.Duration / (quarter ? 4 : 2);
                    due.Add(Remaining(timer, now, mark - left < TimeSpan.FromSeconds(2) ? mark : left));
                    timer.LastLogged = now;
                }
                else if (now - timer.LastLogged >= TimeSpan.FromMinutes(left > TimeSpan.FromHours(1) ? 10 : 1))
                {
                    timer.LastLogged = now;
                    _log.Info($"Timer: {Remaining(timer, now)}");
                }
            }
            if (due.Count > 0) Save();
        }
        if (due.Count > 0) Announce(string.Join(". ", due));
    }

    private static string Remaining(Entry timer, DateTimeOffset now, TimeSpan? left = null) =>
        $"{TimerCommand.Describe(left ?? timer.Left(now))} left on the {timer.Title}{(timer.PausedWith is null ? "" : ", paused")}";

    private void Announce(string message)
    {
        _log.Info($"Timer: {message}");
        _ = Task.Run(async () =>
        {
            try { await _announce(message); }
            catch (Exception ex) { _log.Error("Timer announcement failed", ex); }
        });
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var saved = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_path)) ?? new();
            _timers.AddRange(saved.Where(t => t is { Name.Length: > 0 }));
            if (_timers.Count > 0) _log.Info($"Restored {_timers.Count} timer(s)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log.Warn($"Could not restore timers: {ex.Message}");
        }
    }

    private void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_timers));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"Could not save timers — they won't survive a restart: {ex.Message}");
        }
        RaiseChanged();
    }

    public void Dispose() => _ticker?.Dispose();
}
