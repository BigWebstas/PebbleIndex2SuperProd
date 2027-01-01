using System.Diagnostics;
using System.IO;
using System.Linq;
using Anthropic.Exceptions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Index2SP;

/// <summary>
/// Owns the tray icon, its native menu, the webhook server lifecycle and the background
/// Super Productivity health check. All members touch UI state, so everything runs on the
/// Avalonia UI thread; webhook-server callbacks are marshalled back with the dispatcher.
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly IClassicDesktopStyleApplicationLifetime _desktop;
    private readonly string _configPath;
    private readonly Logger _log;
    private readonly TrayIcon _tray;
    private readonly DispatcherTimer _healthTimer;
    private readonly DispatcherTimer _outboxTimer;
    private readonly Outbox _outbox;

    private AppConfig _config;
    private CaptureTagResolver _captureTag;
    private AiTaskClassifier _classifier;
    private WebhookServer? _server;
    private readonly TimerManager _timers;
    private readonly TimelineStore _timeline;
    private LogWindow? _logWindow;
    private SuperProductivityClient? _healthSpClient;

    private int _created;
    private int _failed;
    private int _tests;
    private bool _outboxFlushInFlight;

    private SpHealth _spHealth = SpHealth.Unknown;
    private int _spFailureStreak;
    private bool _healthCheckInFlight;

    private SpHealth _joplinHealth = SpHealth.Unknown;
    private int _joplinFailureStreak;
    private bool _joplinHealthCheckInFlight;

    private SpHealth _googleHealth = SpHealth.Unknown;
    private int _googleFailureStreak;
    private bool _googleHealthCheckInFlight;

    private SpHealth _beeperHealth = SpHealth.Unknown;
    private int _beeperFailureStreak;
    private bool _beeperHealthCheckInFlight;

    /// <summary>Health state for an integration whose probe goes through <see cref="RunProbeAsync"/>.</summary>
    private sealed class Probe
    {
        public SpHealth Health = SpHealth.Unknown;
        public int FailureStreak;
        public bool InFlight;
    }

    private readonly Probe _homeAssistantProbe = new();
    private readonly Probe _sonarrProbe = new();
    private readonly Probe _radarrProbe = new();

    private SpHealth _telegramHealth = SpHealth.Unknown;
    private int _telegramFailureStreak;
    private bool _telegramHealthCheckInFlight;

    private SpHealth _aiHealth = SpHealth.Unknown;
    private int _aiFailureStreak;
    private bool _aiHealthCheckInFlight;

    private SpHealth _whisperAsrHealth = SpHealth.Unknown;
    private int _whisperAsrFailureStreak;
    private bool _whisperAsrHealthCheckInFlight;

    private UpdateChecker.UpdateInfo? _updateAvailable;
    private bool _updateCheckInFlight;
    private string? _downloadedUpdatePath;
    private bool _updateDownloadInFlight;
    private int? _updateDownloadPercent;
    private readonly DispatcherTimer _updateTimer;

    private IReadOnlyList<SpNamedItem> _projects = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _tags = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _notebooks = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _joplinTags = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _calendars = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _ollamaModels = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _claudeModels = Array.Empty<SpNamedItem>();
    private IReadOnlyList<SpNamedItem> _geminiModels = Array.Empty<SpNamedItem>();

    private static readonly (string Code, string Name)[] WhisperAsrLanguages =
    [
        ("en", "English"),
        ("es", "Spanish (Español)"),
        ("de", "German (Deutsch)"),
        ("fr", "French (Français)"),
        ("it", "Italian (Italiano)"),
        ("pt", "Portuguese (Português)"),
        ("nl", "Dutch (Nederlands)"),
        ("ru", "Russian (Русский)"),
        ("zh", "Chinese (中文)"),
        ("ja", "Japanese (日本語)"),
        ("ko", "Korean (한국어)"),
        ("pl", "Polish (Polski)"),
        ("uk", "Ukrainian (Українська)"),
    ];

    private static readonly (string Id, string Label)[] WhisperModels =
    [
        ("tiny.en", "tiny.en (~75 MB, fastest, English)"),
        ("tiny", "tiny (~75 MB, fastest, Multilingual)"),
        ("base.en", "base.en (~140 MB, recommended, English)"),
        ("base", "base (~140 MB, standard, Multilingual)"),
        ("small.en", "small.en (~460 MB, high accuracy, English)"),
        ("small", "small (~460 MB, high accuracy, Multilingual)"),
    ];

    private static readonly (string Id, string Label)[] AiModels =
    [
        ("claude-haiku-4-5", "Haiku (fast, cheap — default)"),
        ("claude-sonnet-5", "Sonnet (more capable)"),
        ("claude-opus-5", "Opus (most capable)"),
    ];

    private static readonly (string Id, string Label)[] GeminiModels =
    [
        ("gemini-2.5-flash", "Flash (fast, cheap — default)"),
        ("gemini-2.5-pro", "Pro (most capable)"),
    ];

    private static readonly (string Id, string Label)[] OpenAiModels =
    [
        ("gpt-4o-mini", "GPT-4o mini (fast, cheap — default)"),
        ("gpt-4o", "GPT-4o (more capable)"),
    ];

    private static readonly (string Id, string Label)[] AiProviders =
    [
        ("claude", "Claude"),
        ("gemini", "Gemini"),
        ("openai", "OpenAI"),
        ("ollama", "Ollama (local)"),
    ];

    public TrayController(IClassicDesktopStyleApplicationLifetime desktop, AppConfig config, string configPath, Logger log)
    {
        _desktop = desktop;
        _config = config;
        _configPath = configPath;
        _log = log;
        _captureTag = new CaptureTagResolver(config.SuperProductivity, log);
        _classifier = new AiTaskClassifier(config.AiClassifier, log);
        _outbox = new Outbox(AppConfig.ConfigDirectory, log);
        _outbox.ItemDelivered += OnOutboxDelivered;
        _outbox.ItemFailed += OnOutboxFailed;
        _timers = new TimerManager(AppConfig.ConfigDirectory, log, message => TimerAnnouncer.AnnounceAsync(_config, _log, message));
        _timers.Start();
        _timeline = new TimelineStore(AppConfig.ConfigDirectory, log);

        _tray = new TrayIcon
        {
            Icon = IconRenderer.Tray(listening: false, SpHealth.Unknown),
            ToolTipText = "Index2SP",
            IsVisible = true,
        };
        _tray.Clicked += (_, _) => ShowLog();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _tray });

        _healthTimer = new DispatcherTimer();
        _healthTimer.Tick += async (_, _) =>
        {
            // Independent probes — run them together so one slow/unreachable service doesn't
            // delay the rest behind its own timeout.
            await Task.WhenAll(
                RunHealthCheckAsync(manual: false),
                RunJoplinHealthCheckAsync(manual: false),
                RunGoogleCalendarHealthCheckAsync(manual: false),
                RunBeeperHealthCheckAsync(manual: false),
                RunHomeAssistantHealthCheckAsync(manual: false),
                RunSonarrHealthCheckAsync(manual: false),
                RunRadarrHealthCheckAsync(manual: false),
                RunTelegramHealthCheckAsync(manual: false),
                RunAiHealthCheckAsync(manual: false),
                RunWhisperAsrHealthCheckAsync(manual: false));
        };
        ConfigureHealthTimer();

        _outboxTimer = new DispatcherTimer();
        _outboxTimer.Tick += (_, _) => _ = FlushOutboxAsync();
        ConfigureOutboxTimer();

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(24) };
        _updateTimer.Tick += (_, _) => _ = RunUpdateCheckAsync(manual: false);
        ConfigureUpdateTimer();

        RebuildMenu();

        // Start once the dispatcher loop is running so awaits resume on the UI thread.
        Dispatcher.UIThread.Post(() => _ = StartServerAsync(initial: true));
        // Drain anything left in the outbox from a previous run.
        Dispatcher.UIThread.Post(() => _ = FlushOutboxAsync());
        Dispatcher.UIThread.Post(() => _ = RunUpdateCheckAsync(manual: false));
    }

    private void ConfigureHealthTimer()
    {
        _healthTimer.Stop();
        var seconds = _config.HealthCheckSeconds;
        if (seconds > 0)
        {
            _healthTimer.Interval = TimeSpan.FromSeconds(seconds);
            _healthTimer.Start();
        }
    }

    private void ConfigureUpdateTimer()
    {
        _updateTimer.Stop();
        if (_config.CheckForUpdates) _updateTimer.Start();
    }

    private void ConfigureOutboxTimer()
    {
        _outboxTimer.Stop();
        _outboxTimer.Interval = TimeSpan.FromSeconds(_config.OutboxRetrySeconds);
        _outboxTimer.Start();
    }

    // ---- menu ----------------------------------------------------------

    private void RebuildMenu()
    {
        var menu = new NativeMenu();

        var queued = _outbox.PendingCount;

        var counters = $"{_created} created · {_failed} failed";
        if (queued > 0) counters += $" · {queued} queued";
        if (_tests > 0) counters += $" · {_tests} tests";
        menu.Add(Disabled(counters));
        menu.Add(new NativeMenuItemSeparator());

        if (_updateAvailable is { } update)
        {
            if (_downloadedUpdatePath is not null)
                menu.Add(Action($"✓ v{update.Version} downloaded — click to install", LaunchDownloadedUpdate));
            else if (_updateDownloadInFlight)
                menu.Add(Disabled(_updateDownloadPercent is { } pct
                    ? $"⬇ Downloading v{update.Version}… {pct}%"
                    : $"⬇ Downloading v{update.Version}…"));
            else if (update.AssetUrl is not null)
                menu.Add(Action($"⬆ Update available: v{update.Version} — click to download", () => _ = DownloadUpdateAsync(update)));
            else
                menu.Add(Action($"⬆ Update available: v{update.Version}", () => OpenPath(update.Url)));
            menu.Add(new NativeMenuItemSeparator());
        }

        menu.Add(Action(_server?.IsRunning == true ? "Stop listener" : "Start listener",
            () => _ = ToggleServerAsync()));
        menu.Add(Action("Copy webhook URL", CopyWebhookUrl));
        var checkMenu = new NativeMenu();
        checkMenu.Add(Action("Test all connections", () => _ = RunAllConnectionsTestAsync()));
        checkMenu.Add(Action("Refresh projects, tags, notebooks & AI models", () => _ = RefreshListsAsync(notifyOnError: true)));
        menu.Add(new NativeMenuItem("Check & refresh") { Menu = checkMenu });
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(new NativeMenuItem(SpSubmenuTitle()) { Menu = BuildSuperProductivitySubmenu() });
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(Disabled("Destinations"));
        menu.Add(new NativeMenuItem(IntegrationTitle("Joplin notes", _config.Joplin.Enabled, _joplinHealth)) { Menu = BuildJoplinSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Google Calendar", _config.GoogleCalendar.Enabled, _googleHealth)) { Menu = BuildGoogleCalendarSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Beeper messages", _config.Beeper.Enabled, _beeperHealth)) { Menu = BuildBeeperSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Home Assistant", _config.HomeAssistant.Enabled, _homeAssistantProbe.Health)) { Menu = BuildHomeAssistantSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Sonarr", _config.Sonarr.Enabled, _sonarrProbe.Health)) { Menu = BuildArrSubmenu("Sonarr", _config.Sonarr, ArrClient.Kind.Series) });
        menu.Add(new NativeMenuItem(IntegrationTitle("Radarr", _config.Radarr.Enabled, _radarrProbe.Health)) { Menu = BuildArrSubmenu("Radarr", _config.Radarr, ArrClient.Kind.Movie) });
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(Disabled("Services"));
        menu.Add(new NativeMenuItem(IntegrationTitle("AI classifier", _config.AiClassifier.Enabled, _aiHealth)) { Menu = BuildAiClassifierSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Telegram bot", _config.Telegram.Enabled, _telegramHealth)) { Menu = BuildTelegramSubmenu() });
        menu.Add(new NativeMenuItem(IntegrationTitle("Whisper transcription", _config.WhisperAsr.Enabled, _whisperAsrHealth)) { Menu = BuildWhisperAsrSubmenu() });
        menu.Add(new NativeMenuItem(FeatureTitle("Web search", _config.WebSearch.Enabled)) { Menu = BuildWebSearchSubmenu() });
        menu.Add(new NativeMenuItem(FeatureTitle("Webhook receipt", _config.WebhookReceipt.Enabled)) { Menu = BuildWebhookReceiptSubmenu() });
        menu.Add(new NativeMenuItem(FeatureTitle("Timers", _config.Timers.Enabled)) { Menu = BuildTimersSubmenu() });
        menu.Add(new NativeMenuItem(FeatureTitle("Timeline page", _config.Timeline.Enabled)) { Menu = BuildTimelineSubmenu() });
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(new NativeMenuItem("Settings") { Menu = BuildSettingsSubmenu() });
        menu.Add(new NativeMenuItem(_updateAvailable is { } u ? $"Updates (v{u.Version} available)" : "Updates") { Menu = BuildUpdatesSubmenu() });
        menu.Add(new NativeMenuItem("Logs") { Menu = BuildLogsSubmenu() });
        menu.Add(new NativeMenuItemSeparator());

        menu.Add(Disabled($"Index2SP v{AppInfo.Version}"));
        menu.Add(Action("Quit", Quit));

        _tray.Menu = menu;
    }

    private string SpSubmenuTitle() => _spHealth switch
    {
        SpHealth.Ok => "🟢 Super Productivity",
        SpHealth.Unreachable => "🔴 Super Productivity",
        _ => "🟡 Super Productivity",
    };

    private static string IntegrationTitle(string name, bool enabled, SpHealth health)
    {
        if (!enabled) return $"⚪ {name} (disabled)";
        return health switch
        {
            SpHealth.Ok => $"🟢 {name}",
            SpHealth.Unreachable => $"🔴 {name}",
            _ => $"🟡 {name}",
        };
    }

    /// <summary>What each service's last check said and when. Read by the listener's threads.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Message, DateTimeOffset At)> _lastChecks = new();

    /// <summary>Last known health of every enabled service. Uses the cached results of the
    /// background checks, so it answers instantly.</summary>
    private IReadOnlyList<ServiceHealth> BuildHealth()
    {
        var services = new (string Name, bool Enabled, SpHealth Health)[]
        {
            ("Super Productivity", true, _spHealth),
            ("AI classifier", _config.AiClassifier.Enabled, _aiHealth),
            ("Joplin", _config.Joplin.Enabled, _joplinHealth),
            ("Google Calendar", _config.GoogleCalendar.Enabled, _googleHealth),
            ("Beeper", _config.Beeper.Enabled, _beeperHealth),
            ("Home Assistant", _config.HomeAssistant.Enabled, _homeAssistantProbe.Health),
            ("Sonarr", _config.Sonarr.Enabled, _sonarrProbe.Health),
            ("Radarr", _config.Radarr.Enabled, _radarrProbe.Health),
            ("Telegram", _config.Telegram.Enabled, _telegramHealth),
            ("Whisper", _config.WhisperAsr.Enabled, _whisperAsrHealth),
        };
        return services.Where(s => s.Enabled).Select(s =>
            s.Health != SpHealth.Unknown && _lastChecks.TryGetValue(s.Name, out var check)
                ? new ServiceHealth(s.Name, s.Health == SpHealth.Ok ? "ok" : "down", check.Message, check.At)
                : new ServiceHealth(s.Name, "unknown")).ToList();
    }

    /// <summary>One line per service — the reply to a spoken "status" webhook.</summary>
    private string BuildStatusReport() => string.Join("\n", BuildHealth().Select(s =>
        $"{s.Name}: {s.State switch { "ok" => "OK", "down" => "Unreachable", _ => "Not checked yet" }}"));

    // ---- settings on the timeline page ---------------------------------

    /// <summary>A setting the timeline page can change. <see cref="Set"/> goes through the same
    /// method as the tray menu, so saving, health checks and the menu rebuild all happen the same way.</summary>
    private sealed record TimelineSetting(SettingView View, Action<string> Set);

    /// <summary>The tray settings that are safe to change from a browser: on/off switches and picks
    /// from a list. Secrets, addresses and the timeline's own switch and password stay tray-only.</summary>
    private List<TimelineSetting> TimelineSettings()
    {
        var ai = _config.AiClassifier;
        var ha = _config.HomeAssistant;
        var whisper = _config.WhisperAsr;
        var sync = _config.SuperProductivity.SuperSync;
        var isEmbedded = string.Equals(whisper.Mode, "embedded", StringComparison.OrdinalIgnoreCase);
        const string refresh = "Run “Refresh projects, tags, notebooks & AI models” in the tray if the list is empty.";
        IEnumerable<(string, string)> Sorted(IEnumerable<SpNamedItem> items) =>
            items.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).Select(x => (x.Id, x.Title));
        IEnumerable<(string, string)> Named(IReadOnlyList<SpNamedItem> fetched, (string Id, string Label)[] fallback) =>
            fetched.Count > 0 ? fetched.Select(x => (x.Id, x.Title)) : fallback;

        var list = new List<TimelineSetting>
        {
            Toggle("notifications", "General", "Desktop notifications", _config.Notifications,
                () => { _config.Notifications = !_config.Notifications; SaveConfig($"Notifications {(_config.Notifications ? "enabled" : "disabled")}"); }),
            Toggle("updates", "General", "Check for updates automatically", _config.CheckForUpdates, ToggleCheckForUpdates),

            Choice("sp.project", "Super Productivity", "Default project", _config.SuperProductivity.ProjectId ?? "",
                Sorted(_projects).Prepend(("", "Inbox")), SetDefaultProject, refresh),
            Choice("sp.priority", "Super Productivity", "Default priority", _config.SuperProductivity.DefaultPriority.ToString(),
                [("0", "None"), ("1", "Low"), ("2", "Medium"), ("3", "High")], (id, label) => SetDefaultPriority(int.Parse(id), label)),
            Toggle("sp.supersync", "Super Productivity", "SuperSync fallback", sync.Enabled,
                () => { sync.Enabled = !sync.Enabled; SaveConfig($"SuperSync fallback {(sync.Enabled ? "enabled" : "disabled")}"); }),

            Toggle("ai.enabled", "AI classifier", "Enabled", ai.Enabled, ToggleAiEnabled),
            Choice("ai.provider", "AI classifier", "Provider", ai.Provider, AiProviders, SetAiProvider),
            Choice("ai.fallback", "AI classifier", "Fallback provider", ai.FallbackProvider ?? "",
                AiProviders.Where(p => p.Id != ai.Provider).Prepend(("", "None")), SetAiFallbackProvider),
            Choice("ai.claude", "AI classifier", "Claude model", ai.Model, Named(_claudeModels, AiModels), SetAiModel),
            Choice("ai.gemini", "AI classifier", "Gemini model", ai.GeminiModel, Named(_geminiModels, GeminiModels), SetGeminiModel),
            Choice("ai.openai", "AI classifier", "OpenAI model", ai.OpenAiModel, OpenAiModels, SetOpenAiModel),
            Choice("ai.ollama", "AI classifier", "Ollama model", ai.OllamaModel ?? "", Sorted(_ollamaModels), SetOllamaModel, refresh),
            Choice("ai.shopping", "AI classifier", "Shopping project", _config.SuperProductivity.ShoppingProjectId ?? "",
                Sorted(_projects).Prepend(("", "No override")), SetShoppingProject, refresh),
            Toggle("ai.requireTags", "AI classifier", "Require at least one tag", ai.RequireTags, ToggleRequireTags),
            Toggle("ai.defaultTag", "AI classifier", "Always add default tag as well", ai.AlwaysAddDefaultTag, ToggleAlwaysAddDefaultTag),
            Toggle("ai.exclusive", "AI classifier", "Route to one destination only", ai.ExclusiveRouting, ToggleExclusiveRouting),

            Toggle("joplin.enabled", "Joplin", "Enabled", _config.Joplin.Enabled, ToggleJoplinEnabled),
            Choice("joplin.notebook", "Joplin", "Default notebook", _config.Joplin.NotebookId ?? "",
                Sorted(_notebooks).Prepend(("", "Joplin's last-selected notebook")), SetJoplinNotebook, refresh),

            Toggle("calendar.enabled", "Google Calendar", "Enabled", _config.GoogleCalendar.Enabled, ToggleGoogleCalendarEnabled),
            Choice("calendar.id", "Google Calendar", "Default calendar", _config.GoogleCalendar.CalendarId,
                Sorted(_calendars), SetGoogleCalendarId, refresh),

            Toggle("beeper.enabled", "Messaging", "Beeper messages", _config.Beeper.Enabled, ToggleBeeperEnabled),
            Toggle("telegram.enabled", "Messaging", "Telegram bot", _config.Telegram.Enabled, ToggleTelegramEnabled),
            Toggle("websearch.enabled", "Messaging", "Web search", _config.WebSearch.Enabled, ToggleWebSearchEnabled),
            Toggle("receipt.enabled", "Messaging", "Webhook receipt", _config.WebhookReceipt.Enabled, ToggleWebhookReceiptEnabled),

            Toggle("ha.enabled", "Home Assistant", "Enabled", ha.Enabled,
                () => { ha.Enabled = !ha.Enabled; SaveConfig($"Home Assistant {(ha.Enabled ? "enabled" : "disabled")}"); }),
            Toggle("ha.yell", "Home Assistant", "Yell", ha.YellEnabled,
                () => { ha.YellEnabled = !ha.YellEnabled; SaveConfig($"Yell {(ha.YellEnabled ? "enabled" : "disabled")}"); }),
            Toggle("sonarr.enabled", "Media", "Sonarr", _config.Sonarr.Enabled,
                () => { _config.Sonarr.Enabled = !_config.Sonarr.Enabled; SaveConfig($"Sonarr {(_config.Sonarr.Enabled ? "enabled" : "disabled")}"); }),
            Toggle("radarr.enabled", "Media", "Radarr", _config.Radarr.Enabled,
                () => { _config.Radarr.Enabled = !_config.Radarr.Enabled; SaveConfig($"Radarr {(_config.Radarr.Enabled ? "enabled" : "disabled")}"); }),

            Toggle("whisper.enabled", "Whisper transcription", "Enabled", whisper.Enabled, ToggleWhisperAsrEnabled),
            Choice("whisper.mode", "Whisper transcription", "Mode", isEmbedded ? "embedded" : "remote",
                [("embedded", "Embedded (built-in whisper.cpp)"), ("remote", "Remote webservice")], (id, _) => SetWhisperAsrMode(id)),
        };
        if (isEmbedded)
            list.Add(Choice("whisper.model", "Whisper transcription", "Model", whisper.Model ?? "base.en", WhisperModels, (id, _) => SetWhisperAsrModel(id)));
        list.Add(Choice("whisper.language", "Whisper transcription", "Language", whisper.Language ?? "",
            WhisperAsrLanguages.Select(l => (l.Code, l.Name)).Prepend(("", "Auto-detect")), (id, _) => SetWhisperAsrLanguage(id)));
        list.Add(Toggle("timers.enabled", "Timers", "Enabled", _config.Timers.Enabled,
            () => { _config.Timers.Enabled = !_config.Timers.Enabled; SaveConfig($"Timers {(_config.Timers.Enabled ? "enabled" : "disabled")}"); }));
        list.Add(Toggle("timeline.recordings", "Timeline", "Keep recordings", _config.Timeline.KeepRecordings, ToggleKeepRecordings));
        return list;
    }

    private static TimelineSetting Toggle(string key, string group, string label, bool on, Action flip) =>
        new(new SettingView(key, group, label, "toggle", on ? "true" : "false"), value =>
        {
            if (!bool.TryParse(value, out var wanted)) throw new ArgumentException("Expected on or off.");
            if (wanted != on) flip();
        });

    /// <summary>A pick from a list. A current value that isn't in the list (a custom model, a list
    /// not fetched yet) is still offered, so the page shows what's really set.</summary>
    private static TimelineSetting Choice(string key, string group, string label, string current,
        IEnumerable<(string Id, string Label)> choices, Action<string, string> set, string? hint = null)
    {
        var options = choices.Select(c => new SettingOption(c.Id, c.Label)).ToList();
        if (options.All(o => o.Value != current)) options.Insert(0, new SettingOption(current, current.Length == 0 ? "Not set" : current));
        return new(new SettingView(key, group, label, "choice", current, options, hint), value =>
        {
            if (options.FirstOrDefault(o => o.Value == value) is not { } picked) throw new ArgumentException("That isn't one of the choices.");
            if (picked.Value != current) set(picked.Value, picked.Label);
        });
    }

    /// <summary>Applies a change from the timeline page; returns why it couldn't, or null.</summary>
    private string? ChangeTimelineSetting(string key, string value)
    {
        if (TimelineSettings().FirstOrDefault(t => t.View.Key == key) is not { } setting) return "That setting can't be changed from here.";
        try { setting.Set(value); }
        catch (ArgumentException ex) { return ex.Message; }
        return null;
    }

    private static string FeatureTitle(string name, bool enabled) =>
        enabled ? $"🟢 {name}" : $"⚪ {name} (disabled)";

    private NativeMenu BuildSettingsSubmenu()
    {
        var m = new NativeMenu();
        m.Add(Action("Edit config…", OpenConfig));
        m.Add(Action("Reload config", () => _ = ReloadConfigAsync()));
        var startup = new NativeMenuItem("Start at login")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = StartupManager.IsSupported && SafeStartupEnabled(),
            IsEnabled = StartupManager.IsSupported,
        };
        startup.Click += (_, _) => ToggleStartup();
        m.Add(startup);
        return m;
    }

    private NativeMenu BuildUpdatesSubmenu()
    {
        var m = new NativeMenu();
        var checkUpdates = new NativeMenuItem("Check automatically")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = _config.CheckForUpdates,
        };
        checkUpdates.Click += (_, _) => ToggleCheckForUpdates();
        m.Add(checkUpdates);
        m.Add(Action("Check now", () => _ = RunUpdateCheckAsync(manual: true)));
        if (_updateAvailable is { } avail)
            m.Add(Action($"Open release page (v{avail.Version})", () => OpenPath(avail.Url)));
        return m;
    }

    private NativeMenu BuildLogsSubmenu()
    {
        var m = new NativeMenu();
        m.Add(Action("View log", ShowLog));
        m.Add(Action("Open log folder", () => OpenPath(_log.LogDirectory)));
        return m;
    }

    private static NativeMenuItem Disabled(string header) => new(header) { IsEnabled = false };

    private static NativeMenuItem Action(string header, Action onClick)
    {
        var item = new NativeMenuItem(header);
        item.Click += (_, _) => onClick();
        return item;
    }

    private string StatusLine() => _server?.IsRunning == true
        ? $"Listening on {_config.ListenAddress}:{_config.Port}{_config.WebhookPath}"
        : "Listener stopped";

    private NativeMenu BuildProjectSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.SuperProductivity.ProjectId ?? "";

        var none = new NativeMenuItem("(Inbox / no project)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current.Length == 0,
        };
        none.Click += (_, _) => SetDefaultProject("", "Inbox");
        m.Add(none);

        if (_projects.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects & tags”)") { IsEnabled = false });
            return m;
        }

        m.Add(new NativeMenuItemSeparator());
        foreach (var p in _projects.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = p.Id;
            var title = p.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetDefaultProject(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildTagsSubmenu()
    {
        var m = new NativeMenu();
        var selected = new HashSet<string>(_config.SuperProductivity.TagIds ?? new List<string>(), StringComparer.Ordinal);

        if (_tags.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects & tags”)") { IsEnabled = false });
            return m;
        }

        foreach (var t in _tags.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = t.Id;
            var title = t.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = selected.Contains(id),
            };
            item.Click += (_, _) => ToggleDefaultTag(id, title);
            m.Add(item);
        }

        m.Add(new NativeMenuItemSeparator());
        var clear = new NativeMenuItem("Clear all") { IsEnabled = selected.Count > 0 };
        clear.Click += (_, _) =>
        {
            (_config.SuperProductivity.TagIds ??= new List<string>()).Clear();
            SaveConfig("cleared all default tags");
        };
        m.Add(clear);
        return m;
    }

    private NativeMenu BuildPrioritySubmenu()
    {
        var m = new NativeMenu();
        var current = _config.SuperProductivity.DefaultPriority;
        foreach (var (value, label) in new[] { (0, "None"), (1, "Low"), (2, "Medium"), (3, "High") })
        {
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = value == current,
            };
            item.Click += (_, _) => SetDefaultPriority(value, label);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildSuperProductivitySubmenu()
    {
        var m = new NativeMenu();
        var queued = _outbox.PendingCount;

        m.Add(Action("Test connection", () => _ = RunHealthCheckAsync(manual: true)));
        if (queued > 0)
            m.Add(Action($"Retry {queued} queued task{(queued == 1 ? "" : "s")} now",
                () => _ = FlushOutboxAsync()));
        m.Add(new NativeMenuItemSeparator());

        m.Add(new NativeMenuItem("Default project") { Menu = BuildProjectSubmenu() });
        m.Add(new NativeMenuItem("Default tags") { Menu = BuildTagsSubmenu() });
        m.Add(new NativeMenuItem("Default priority") { Menu = BuildPrioritySubmenu() });
        m.Add(new NativeMenuItemSeparator());
        m.Add(new NativeMenuItem(FeatureTitle("SuperSync fallback", _config.SuperProductivity.SuperSync.Enabled))
            { Menu = BuildSuperSyncSubmenu() });
        return m;
    }

    private NativeMenu BuildSuperSyncSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.SuperProductivity.SuperSync;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.Enabled = !cfg.Enabled;
            SaveConfig($"SuperSync fallback {(cfg.Enabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action($"Server URL… ({cfg.BaseUrl})", () => _ = SetSuperSyncUrlAsync()));
        m.Add(Action(string.IsNullOrWhiteSpace(cfg.AccessToken) ? "Set access token…" : "Change access token…",
            () => _ = SetSuperSyncTokenAsync()));
        m.Add(Action(string.IsNullOrEmpty(cfg.EncryptionPassword) ? "Set encryption password…" : "Change encryption password…",
            () => _ = SetSuperSyncPasswordAsync()));
        m.Add(Action("Test connection", () => _ = RunSuperSyncTestAsync()));
        m.Add(Disabled("Used only when Super Productivity's Local REST API can't be reached"));
        return m;
    }

    private async Task SetSuperSyncUrlAsync()
    {
        var value = await InputDialog.ShowAsync("SuperSync server URL",
            "The hosted server is https://sync.super-productivity.com — or enter your self-hosted one.\n" +
            "Leave blank to keep the current one.", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        _config.SuperProductivity.SuperSync.BaseUrl = value.Trim().TrimEnd('/');
        SaveConfig("SuperSync server URL updated");
    }

    private async Task SetSuperSyncTokenAsync()
    {
        var value = await InputDialog.ShowAsync("SuperSync access token",
            "Log in on your SuperSync server's web page and paste the access token it shows\n" +
            "(the same token Super Productivity's sync settings use). Leave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.SuperProductivity.SuperSync.AccessToken = value.Trim();
        SaveConfig("SuperSync access token updated");
    }

    private async Task SetSuperSyncPasswordAsync()
    {
        var value = await InputDialog.ShowAsync("SuperSync encryption password",
            "Exactly the encryption password set in Super Productivity's sync settings.\n" +
            "Leave blank to keep the current one.");
        if (string.IsNullOrEmpty(value)) return;

        _config.SuperProductivity.SuperSync.EncryptionPassword = value;
        SaveConfig("SuperSync encryption password updated");
    }

    private async Task RunSuperSyncTestAsync()
    {
        var cfg = _config.SuperProductivity.SuperSync;
        if (string.IsNullOrWhiteSpace(cfg.AccessToken) || string.IsNullOrEmpty(cfg.EncryptionPassword))
        {
            Notify("SuperSync", "Set an access token and encryption password first.", NotifyKind.Warning, force: true);
            return;
        }
        try
        {
            using var client = new SuperSyncClient(cfg);
            var message = await client.TestAsync();
            _log.Info($"SuperSync test: {message}");
            Notify("SuperSync", message, NotifyKind.Info, force: true);
        }
        catch (Exception ex)
        {
            _log.Warn($"SuperSync test failed: {ex.Message}");
            Notify("SuperSync — test failed", ex.Message, NotifyKind.Error, force: true);
        }
    }

    private NativeMenu BuildAiClassifierSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleAiEnabled();
        m.Add(enabled);

        m.Add(new NativeMenuItem("Provider") { Menu = BuildAiProviderSubmenu() });
        m.Add(new NativeMenuItem("Fallback provider") { Menu = BuildAiFallbackProviderSubmenu() });
        m.Add(new NativeMenuItem("Claude") { Menu = BuildClaudeSubmenu() });
        m.Add(new NativeMenuItem("Gemini") { Menu = BuildGeminiSubmenu() });
        m.Add(new NativeMenuItem("OpenAI") { Menu = BuildOpenAiSubmenu() });
        m.Add(new NativeMenuItem("Ollama") { Menu = BuildOllamaSubmenu() });
        m.Add(new NativeMenuItem("Shopping project") { Menu = BuildShoppingProjectSubmenu() });
        m.Add(new NativeMenuItemSeparator());

        var requireTags = new NativeMenuItem("Require at least one tag")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.RequireTags,
        };
        requireTags.Click += (_, _) => ToggleRequireTags();
        m.Add(requireTags);
        m.Add(Disabled(cfg.RequireTags
            ? "On: must pick an SP tag, and a Joplin tag for notes"
            : "Off: every task/note just gets its default tags"));

        var alwaysAddDefaultTag = new NativeMenuItem("Always add default tag as well")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.AlwaysAddDefaultTag,
            IsEnabled = cfg.RequireTags,
        };
        alwaysAddDefaultTag.Click += (_, _) => ToggleAlwaysAddDefaultTag();
        m.Add(alwaysAddDefaultTag);
        m.Add(Disabled(cfg.AlwaysAddDefaultTag && cfg.RequireTags
            ? "On: default tags are added alongside the AI's picks"
            : "Off: the AI's tag picks replace the default tags"));

        var exclusiveRouting = new NativeMenuItem("Route to one destination only")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.ExclusiveRouting,
        };
        exclusiveRouting.Click += (_, _) => ToggleExclusiveRouting();
        m.Add(exclusiveRouting);
        m.Add(Disabled(cfg.ExclusiveRouting
            ? "On: SP task only on failure"
            : "Off: SP task created alongside"));

        m.Add(new NativeMenuItemSeparator());
        m.Add(Action("Test connection", () => _ = RunAiHealthCheckAsync(manual: true)));
        m.Add(Disabled($"Using {DescribeProvider(cfg.Provider)} — {(HasCredentialFor(cfg.Provider) ? "credential is set" : "no credential set")}"));
        if (!string.IsNullOrWhiteSpace(cfg.FallbackProvider))
            m.Add(Disabled($"Falls back to {DescribeProvider(cfg.FallbackProvider)} if that fails"));
        return m;
    }

    private static string DescribeProvider(string provider) =>
        AiProviders.FirstOrDefault(p => p.Id == provider).Label ?? "Claude";

    private bool HasCredentialFor(string provider) => provider switch
    {
        "gemini" => !string.IsNullOrWhiteSpace(_config.AiClassifier.GeminiApiKey),
        "openai" => !string.IsNullOrWhiteSpace(_config.AiClassifier.OpenAiApiKey),
        "ollama" => !string.IsNullOrWhiteSpace(_config.AiClassifier.OllamaModel),
        _ => !string.IsNullOrWhiteSpace(_config.AiClassifier.ApiKey),
    };

    private NativeMenu BuildAiProviderSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.AiClassifier.Provider;

        foreach (var (id, label) in AiProviders)
        {
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetAiProvider(id, label);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildAiFallbackProviderSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;
        var current = cfg.FallbackProvider;

        var none = new NativeMenuItem("(None)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = string.IsNullOrWhiteSpace(current),
        };
        none.Click += (_, _) => SetAiFallbackProvider("", "(None)");
        m.Add(none);

        foreach (var (id, label) in AiProviders)
        {
            if (id == cfg.Provider) continue; // falling back to the primary provider is a no-op
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetAiFallbackProvider(id, label);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildClaudeSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ApiKey) ? "Set API key…" : "Change API key…",
            () => _ = SetApiKeyAsync()));
        m.Add(new NativeMenuItem("Model") { Menu = BuildAiModelSubmenu() });
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ApiKey) ? "No API key set" : "API key is set"));
        m.Add(Disabled(_claudeModels.Count > 0
            ? $"{_claudeModels.Count} models loaded from your account"
            : "Showing built-in defaults — Refresh projects, tags, notebooks & AI models to pull your account's real list"));
        return m;
    }

    private NativeMenu BuildGeminiSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.GeminiApiKey) ? "Set API key…" : "Change API key…",
            () => _ = SetGeminiApiKeyAsync()));
        m.Add(new NativeMenuItem("Model") { Menu = BuildGeminiModelSubmenu() });
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.GeminiApiKey) ? "No API key set" : "API key is set"));
        m.Add(Disabled(_geminiModels.Count > 0
            ? $"{_geminiModels.Count} models loaded from your account"
            : "Showing built-in defaults — Refresh projects, tags, notebooks & AI models to pull your account's real list"));
        return m;
    }

    private NativeMenu BuildOpenAiSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.OpenAiApiKey) ? "Set API key…" : "Change API key…",
            () => _ = SetOpenAiApiKeyAsync()));
        m.Add(new NativeMenuItem("Model") { Menu = BuildOpenAiModelSubmenu() });
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.OpenAiApiKey) ? "No API key set" : "API key is set"));
        return m;
    }

    private NativeMenu BuildOllamaSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.AiClassifier;

        m.Add(Action("Set server URL…", () => _ = SetOllamaBaseUrlAsync()));
        m.Add(new NativeMenuItem("Model") { Menu = BuildOllamaModelSubmenu() });
        m.Add(Disabled($"Server: {cfg.OllamaBaseUrl}"));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.OllamaModel) ? "No model set" : $"Model: {cfg.OllamaModel}"));
        m.Add(Disabled("Local model must support tool calling — can't be forced, falls back if ignored"));
        return m;
    }

    private NativeMenu BuildOllamaModelSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.AiClassifier.OllamaModel ?? "";

        if (_ollamaModels.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects, tags, notebooks & AI models” with the server reachable)") { IsEnabled = false });
            return m;
        }

        foreach (var model in _ollamaModels.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = model.Id;
            var title = model.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetOllamaModel(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildGeminiModelSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.AiClassifier.GeminiModel;
        var models = _geminiModels.Count > 0
            ? _geminiModels
            : GeminiModels.Select(x => new SpNamedItem(x.Id, x.Label)).ToList();

        foreach (var model in models)
        {
            var id = model.Id;
            var title = model.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetGeminiModel(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildOpenAiModelSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.AiClassifier.OpenAiModel;

        foreach (var (id, label) in OpenAiModels)
        {
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetOpenAiModel(id, label);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildShoppingProjectSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.SuperProductivity.ShoppingProjectId ?? "";

        var none = new NativeMenuItem("(no override — use the classifier's own pick)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current.Length == 0,
        };
        none.Click += (_, _) => SetShoppingProject("", "no override");
        m.Add(none);

        if (_projects.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects, tags, notebooks & AI models”)") { IsEnabled = false });
            return m;
        }

        m.Add(new NativeMenuItemSeparator());
        foreach (var p in _projects.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = p.Id;
            var title = p.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetShoppingProject(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildAiModelSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.AiClassifier.Model;
        var models = _claudeModels.Count > 0
            ? _claudeModels
            : AiModels.Select(x => new SpNamedItem(x.Id, x.Label)).ToList();

        foreach (var model in models)
        {
            var id = model.Id;
            var title = model.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetAiModel(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildJoplinSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.Joplin;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleJoplinEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.AuthToken) ? "Set auth token…" : "Change auth token…",
            () => _ = SetJoplinTokenAsync()));
        m.Add(new NativeMenuItem("Default notebook") { Menu = BuildJoplinNotebookSubmenu() });
        m.Add(new NativeMenuItem("Default tag") { Menu = BuildJoplinTagsSubmenu() });
        m.Add(Action("Test connection", () => _ = RunJoplinHealthCheckAsync(manual: true)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.AuthToken) ? "No auth token set" : "Auth token is set"));
        return m;
    }

    private NativeMenu BuildJoplinTagsSubmenu()
    {
        var m = new NativeMenu();
        var selected = new HashSet<string>(_config.Joplin.DefaultTagIds ?? new List<string>(), StringComparer.Ordinal);

        if (_joplinTags.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects, tags, notebooks & AI models”)") { IsEnabled = false });
            return m;
        }

        foreach (var t in _joplinTags.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = t.Id;
            var title = t.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = selected.Contains(id),
            };
            item.Click += (_, _) => ToggleJoplinDefaultTag(id, title);
            m.Add(item);
        }

        m.Add(new NativeMenuItemSeparator());
        var clear = new NativeMenuItem("Clear all") { IsEnabled = selected.Count > 0 };
        clear.Click += (_, _) =>
        {
            (_config.Joplin.DefaultTagIds ??= new List<string>()).Clear();
            SaveConfig("cleared all Joplin default tags");
        };
        m.Add(clear);
        return m;
    }

    private NativeMenu BuildJoplinNotebookSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.Joplin.NotebookId ?? "";

        var none = new NativeMenuItem("(Joplin's last-selected notebook)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current.Length == 0,
        };
        none.Click += (_, _) => SetJoplinNotebook("", "Joplin's last-selected notebook");
        m.Add(none);

        if (_notebooks.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects, tags, notebooks & AI models”)") { IsEnabled = false });
            return m;
        }

        m.Add(new NativeMenuItemSeparator());
        foreach (var n in _notebooks.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = n.Id;
            var title = n.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetJoplinNotebook(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildGoogleCalendarSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.GoogleCalendar;
        var connected = !string.IsNullOrWhiteSpace(cfg.RefreshToken);

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleGoogleCalendarEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ClientId) ? "Set client ID…" : "Change client ID…",
            () => _ = SetGoogleClientIdAsync()));
        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ClientSecret) ? "Set client secret…" : "Change client secret…",
            () => _ = SetGoogleClientSecretAsync()));
        m.Add(Action(connected ? "Reconnect…" : "Connect…", () => _ = ConnectGoogleCalendarAsync()));
        if (connected)
            m.Add(Action("Disconnect", DisconnectGoogleCalendar));
        m.Add(new NativeMenuItem("Default calendar") { Menu = BuildGoogleCalendarPickerSubmenu() });
        m.Add(Action("Test connection", () => _ = RunGoogleCalendarHealthCheckAsync(manual: true)));
        m.Add(Disabled(connected ? "Connected" : "Not connected"));
        return m;
    }

    private NativeMenu BuildGoogleCalendarPickerSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.GoogleCalendar.CalendarId;

        if (_calendars.Count == 0)
        {
            m.Add(new NativeMenuItem("(run “Refresh projects, tags, notebooks & AI models” once connected)") { IsEnabled = false });
            return m;
        }

        foreach (var c in _calendars.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase))
        {
            var id = c.Id;
            var title = c.Title;
            var item = new NativeMenuItem(title)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = id == current,
            };
            item.Click += (_, _) => SetGoogleCalendarId(id, title);
            m.Add(item);
        }
        return m;
    }

    private NativeMenu BuildBeeperSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.Beeper;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleBeeperEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ApiToken) ? "Set API token…" : "Change API token…",
            () => _ = SetBeeperTokenAsync()));
        m.Add(Action("Test connection", () => _ = RunBeeperHealthCheckAsync(manual: true)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ApiToken) ? "No API token set" : "API token is set"));
        m.Add(Disabled("Sends only when the recipient's name matches exactly one existing chat"));
        return m;
    }

    private NativeMenu BuildArrSubmenu(string name, AppConfig.ArrConfig cfg, ArrClient.Kind kind)
    {
        var m = new NativeMenu();

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.Enabled = !cfg.Enabled;
            SaveConfig($"{name} {(cfg.Enabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action("Set URL…", () => _ = SetIntegrationValueAsync(name, "URL", masked: false, v => cfg.BaseUrl = v.TrimEnd('/'))));
        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ApiKey) ? "Set API key…" : "Change API key…",
            () => _ = SetIntegrationValueAsync(name, "API key", masked: true, v => cfg.ApiKey = v)));
        m.Add(Action($"Test {name} connection", () => _ = kind == ArrClient.Kind.Series ? RunSonarrHealthCheckAsync(manual: true) : RunRadarrHealthCheckAsync(manual: true)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ApiKey) ? "No API key set" : "API key is set"));
        m.Add(Disabled(kind == ArrClient.Kind.Series
            ? "Adds the first match for a spoken show title, monitored and searched"
            : "Adds the first match for a spoken movie title, monitored and searched"));
        return m;
    }

    private NativeMenu BuildHomeAssistantSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.HomeAssistant;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.Enabled = !cfg.Enabled;
            SaveConfig($"Home Assistant {(cfg.Enabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action("Set URL…", () => _ = SetIntegrationValueAsync("Home Assistant", "URL", masked: false, v => cfg.BaseUrl = v.TrimEnd('/'))));
        m.Add(Action(string.IsNullOrWhiteSpace(cfg.AccessToken) ? "Set access token…" : "Change access token…",
            () => _ = SetIntegrationValueAsync("Home Assistant", "access token", masked: true, v => cfg.AccessToken = v)));
        m.Add(Action("Test Home Assistant connection", () => _ = RunHomeAssistantHealthCheckAsync(manual: true)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.AccessToken) ? "No access token set" : "Access token is set"));
        m.Add(Disabled("Controls lights, switches, fans, covers, scenes, scripts; reads doors, locks, thermostats"));
        m.Add(new NativeMenuItem("Yell") { Menu = BuildYellSubmenu() });
        return m;
    }

    private NativeMenu BuildYellSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.HomeAssistant;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.YellEnabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.YellEnabled = !cfg.YellEnabled;
            SaveConfig($"Yell {(cfg.YellEnabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action("Set script…", () => _ = SetIntegrationValueAsync("Yell", "script (e.g. script.say_greeting)", masked: false, v => cfg.YellScript = v)));
        m.Add(Action("Set intro…", () => _ = SetIntegrationValueAsync("Yell", "intro, spoken before your words", masked: false, v => cfg.YellIntro = v)));
        m.Add(Action("Set mute entity…", () => _ = SetIntegrationValueAsync("Yell", "mute entity (no yelling while it is on)", masked: false, v => cfg.YellDisabledBy = v)));
        m.Add(Disabled(cfg.YellScript.Length == 0 ? "No script set" : $"Script: {cfg.YellScript}"));
        if (cfg.YellDisabledBy.Length > 0) m.Add(Disabled($"Muted while {cfg.YellDisabledBy} is on"));
        m.Add(Disabled("Say \"yell dinner is ready\" — spoken out loud, no task created"));
        return m;
    }

    private async Task SetIntegrationValueAsync(string name, string what, bool masked, Action<string> apply)
    {
        var value = await InputDialog.ShowAsync($"{name} {what}", $"Enter the {name} {what}.", masked);
        if (string.IsNullOrWhiteSpace(value)) return;
        apply(value.Trim());
        SaveConfig($"{name} {what} updated");
    }

    private NativeMenu BuildTelegramSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.Telegram;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleTelegramEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.BotToken) ? "Set bot token…" : "Change bot token…",
            () => _ = SetTelegramBotTokenAsync()));
        m.Add(Action("Test connection", () => _ = RunTelegramHealthCheckAsync(manual: true)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.BotToken) ? "No bot token set" : "Bot token is set"));
        m.Add(Disabled("Just the bot connection — set each destination chat under Web search / Webhook receipt"));
        return m;
    }

    private NativeMenu BuildWhisperAsrSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.WhisperAsr;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleWhisperAsrEnabled();
        m.Add(enabled);

        m.Add(new NativeMenuItemSeparator());

        var isEmbedded = string.Equals(cfg.Mode, "embedded", StringComparison.OrdinalIgnoreCase);
        var modeMenu = new NativeMenu();
        var embeddedMode = new NativeMenuItem("Embedded (built-in whisper.cpp, zero Docker)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = isEmbedded,
        };
        embeddedMode.Click += (_, _) => SetWhisperAsrMode("embedded");
        modeMenu.Add(embeddedMode);

        var remoteMode = new NativeMenuItem("Remote webservice (external container)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = !isEmbedded,
        };
        remoteMode.Click += (_, _) => SetWhisperAsrMode("remote");
        modeMenu.Add(remoteMode);
        m.Add(new NativeMenuItem("Mode") { Menu = modeMenu });

        if (isEmbedded)
        {
            m.Add(new NativeMenuItem("Model") { Menu = BuildWhisperModelSubmenu() });
        }
        else
        {
            m.Add(Action("Set server URL (http://host:port)…", () => _ = SetWhisperAsrEndpointAsync()));
            m.Add(Action("Set model name…", () => _ = SetWhisperAsrCustomModelAsync()));
            m.Add(Action("Set API key (optional)…", () => _ = SetWhisperAsrApiKeyAsync()));
            m.Add(new NativeMenuItem("Protocol") { Menu = BuildWhisperAsrProtocolSubmenu() });
        }

        m.Add(new NativeMenuItem("Language") { Menu = BuildWhisperAsrLanguageSubmenu() });
        m.Add(Action(isEmbedded ? "Test model / inference" : "Test connection", () => _ = RunWhisperAsrHealthCheckAsync(manual: true)));

        m.Add(new NativeMenuItemSeparator());
        if (isEmbedded)
        {
            m.Add(Disabled("Engine: Embedded whisper.cpp"));
            m.Add(Disabled($"Model: {cfg.Model}"));
        }
        else
        {
            var isParakeet = (cfg.Model ?? "").Contains("parakeet", StringComparison.OrdinalIgnoreCase);
            m.Add(Disabled(isParakeet ? "Engine: Remote Parakeet ASR" : "Engine: Remote ASR"));
            m.Add(Disabled($"Server: {cfg.BaseUrl}"));
            m.Add(Disabled($"Protocol: {cfg.Format} (model: {cfg.Model})"));
        }
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.Language) ? "Language: auto-detect" : $"Language: {cfg.Language}"));
        m.Add(Disabled("Only used for voice notes Pebble did not transcribe on-device"));
        return m;
    }

    private NativeMenu BuildWhisperModelSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.WhisperAsr.Model ?? "base.en";

        foreach (var (id, label) in WhisperModels)
        {
            var isChecked = string.Equals(id, current, StringComparison.OrdinalIgnoreCase);
            var item = new NativeMenuItem(label)
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = isChecked,
            };
            item.Click += (_, _) => SetWhisperAsrModel(id);
            m.Add(item);
        }

        m.Add(new NativeMenuItemSeparator());
        m.Add(Action("Custom model or file path…", () => _ = SetWhisperAsrCustomModelAsync()));
        return m;
    }

    private NativeMenu BuildWhisperAsrLanguageSubmenu()
    {
        var m = new NativeMenu();
        var current = _config.WhisperAsr.Language ?? "";

        var autoItem = new NativeMenuItem("Auto-detect (server default)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = string.IsNullOrWhiteSpace(current),
        };
        autoItem.Click += (_, _) => SetWhisperAsrLanguage("");
        m.Add(autoItem);
        m.Add(new NativeMenuItemSeparator());

        var seenCurrent = string.IsNullOrWhiteSpace(current);
        foreach (var (code, name) in WhisperAsrLanguages)
        {
            var isCurrent = string.Equals(code, current, StringComparison.OrdinalIgnoreCase);
            if (isCurrent) seenCurrent = true;
            var item = new NativeMenuItem($"{name} ({code})")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = isCurrent,
            };
            item.Click += (_, _) => SetWhisperAsrLanguage(code);
            m.Add(item);
        }

        if (!seenCurrent && !string.IsNullOrWhiteSpace(current))
        {
            var customItem = new NativeMenuItem($"{current} (custom)")
            {
                ToggleType = NativeMenuItemToggleType.CheckBox,
                IsChecked = true,
            };
            customItem.Click += (_, _) => SetWhisperAsrLanguage(current);
            m.Add(customItem);
        }

        m.Add(new NativeMenuItemSeparator());
        m.Add(Action("Custom language code…", () => _ = SetWhisperAsrLanguageAsync()));
        return m;
    }

    private NativeMenu BuildWebSearchSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.WebSearch;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleWebSearchEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ChatId) ? "Set Telegram chat ID…" : "Change Telegram chat ID…",
            () => _ = SetWebSearchChatIdAsync()));
        m.Add(Action("Send test message", () => _ = SendTelegramTestMessageAsync("Web search", cfg.ChatId)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ChatId) ? "No chat ID set" : $"Chat ID: {cfg.ChatId}"));
        m.Add(Disabled("Searches via Claude's web search tool — needs a Claude API key and Telegram enabled"));
        return m;
    }

    private NativeMenu BuildWebhookReceiptSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.WebhookReceipt;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) => ToggleWebhookReceiptEnabled();
        m.Add(enabled);

        m.Add(Action(string.IsNullOrWhiteSpace(cfg.ChatId) ? "Set Telegram chat ID…" : "Change Telegram chat ID…",
            () => _ = SetWebhookReceiptChatIdAsync()));
        m.Add(Action("Send test message", () => _ = SendTelegramTestMessageAsync("Webhook receipt", cfg.ChatId)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ChatId) ? "No chat ID set" : $"Chat ID: {cfg.ChatId}"));
        m.Add(Disabled("Sends \"Webhook Received, ...\" for every capture — needs Telegram enabled"));
        return m;
    }

    private NativeMenu BuildTimersSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.Timers;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.Enabled = !cfg.Enabled;
            SaveConfig($"Timers {(cfg.Enabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action("Set Telegram chat ID…", () => _ = SetIntegrationValueAsync("Timers", "Telegram chat ID", masked: false, v => cfg.ChatId = v)));
        m.Add(Disabled(string.IsNullOrWhiteSpace(cfg.ChatId) ? "Using the webhook receipt chat" : $"Chat ID: {cfg.ChatId}"));
        m.Add(Disabled(_config.HomeAssistant.CanYell ? "Spoken through Home Assistant" : "Not spoken — set up Home Assistant → Yell"));
        m.Add(Disabled("Say \"set a pasta timer for 10 minutes\", \"pause the timer\", \"how much time is left\""));
        return m;
    }

    private NativeMenu BuildTimelineSubmenu()
    {
        var m = new NativeMenu();
        var cfg = _config.Timeline;

        var enabled = new NativeMenuItem("Enabled")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.Enabled,
        };
        enabled.Click += (_, _) =>
        {
            cfg.Enabled = !cfg.Enabled;
            SaveConfig($"Timeline {(cfg.Enabled ? "enabled" : "disabled")}");
        };
        m.Add(enabled);

        m.Add(Action(cfg.Password.Length == 0 ? "Set password…" : "Change password…", () => _ = SetTimelinePasswordAsync()));
        if (cfg.IsServed)
        {
            var host = _config.ListenAddress is "0.0.0.0" or "::" or "*" ? "127.0.0.1" : _config.ListenAddress;
            m.Add(Action("Open timeline", () => OpenPath($"http://{host}:{_config.Port}{TimelineSite.Path}")));
        }
        else
        {
            m.Add(Disabled("Page is off until it's enabled and has a password"));
        }
        var recordings = new NativeMenuItem("Keep recordings")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = cfg.KeepRecordings,
        };
        recordings.Click += (_, _) => ToggleKeepRecordings();
        m.Add(recordings);
        m.Add(Disabled($"Keeps {cfg.RetentionDays} days of webhooks and what they did"));
        return m;
    }

    private void ToggleKeepRecordings()
    {
        _config.Timeline.KeepRecordings = !_config.Timeline.KeepRecordings;
        SaveConfig($"Keeping recordings {(_config.Timeline.KeepRecordings ? "enabled" : "disabled")}");
    }

    private async Task SetTimelinePasswordAsync()
    {
        const int min = AppConfig.TimelineConfig.MinPasswordLength;
        var value = (await InputDialog.ShowAsync("Timeline password", $"Password for the timeline page, at least {min} characters.", masked: true))?.Trim();
        if (string.IsNullOrEmpty(value)) return;
        if (value.Length < min)
        {
            Notify("Password not changed", $"It needs at least {min} characters.", NotifyKind.Error, force: true);
            return;
        }
        _config.Timeline.Password = value;
        SaveConfig("Timeline password updated");
    }

    // ---- server lifecycle --------------------------------------------

    private async Task StartServerAsync(bool initial = false)
    {
        try
        {
            _server = new WebhookServer(_config, _log, _captureTag, _outbox, _classifier, AppConfig.ConfigDirectory);
            _server.TaskCreated += OnTaskCreated;
            _server.WebhookFailed += OnWebhookFailed;
            _server.TaskQueued += OnTaskQueued;
            _server.TestEventReceived += OnTestEventReceived;
            _server.StatusReport = BuildStatusReport;
            _server.Settings = () => Dispatcher.UIThread.InvokeAsync(() => (IReadOnlyList<SettingView>)TimelineSettings().Select(t => t.View).ToList()).GetTask();
            _server.ChangeSetting = (key, value) => Dispatcher.UIThread.InvokeAsync(() => ChangeTimelineSetting(key, value)).GetTask();
            _server.Health = BuildHealth;
            _server.Timers = _timers;
            _server.Timeline = _timeline;
            await _server.StartAsync();
            RefreshTray();
            if (!initial) Notify("Listener started", StatusLine(), NotifyKind.Info);
            _ = RunHealthCheckAsync(manual: false);
            _ = RunJoplinHealthCheckAsync(manual: false);
            _ = RunGoogleCalendarHealthCheckAsync(manual: false);
            _ = RunBeeperHealthCheckAsync(manual: false);
            _ = RunHomeAssistantHealthCheckAsync(manual: false);
            _ = RunSonarrHealthCheckAsync(manual: false);
            _ = RunRadarrHealthCheckAsync(manual: false);
            _ = RunTelegramHealthCheckAsync(manual: false);
            _ = RunAiHealthCheckAsync(manual: false);
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
            _ = RefreshListsAsync(notifyOnError: false);
        }
        catch (Exception ex)
        {
            _log.Error("Failed to start webhook listener", ex);
            _server = null;
            RefreshTray();
            Notify("Listener failed to start", ex.Message, NotifyKind.Error);
        }
    }

    /// <summary>
    /// Synchronously drains the webhook server. Safe to call from a non-UI thread (e.g. a POSIX
    /// signal handler) — does not touch the dispatcher or any Avalonia object.
    /// </summary>
    public void StopServerForShutdown()
    {
        var server = _server;
        if (server is null) return;
        try { server.StopAsync().GetAwaiter().GetResult(); }
        catch (Exception ex) { _log.Warn($"webhook server stop: {ex.Message}"); }
    }

    private async Task StopServerAsync()
    {
        if (_server is null) return;
        _server.TaskCreated -= OnTaskCreated;
        _server.WebhookFailed -= OnWebhookFailed;
        _server.TaskQueued -= OnTaskQueued;
        _server.TestEventReceived -= OnTestEventReceived;
        await _server.StopAsync();
        _server = null;
        RefreshTray();
    }

    private async Task ToggleServerAsync()
    {
        if (_server?.IsRunning == true)
        {
            await StopServerAsync();
            Notify("Listener stopped", "No longer accepting Pebble webhooks", NotifyKind.Info);
        }
        else
        {
            await StartServerAsync();
        }
    }

    private async Task ReloadConfigAsync()
    {
        try
        {
            _config = AppConfig.LoadOrCreate(_configPath);
            _log.Info("Config reloaded");
            if (_config.UndecryptableSecrets > 0)
                _log.Warn($"{_config.UndecryptableSecrets} secret(s) in config.json couldn't be decrypted — secret.key beside it is missing or was replaced. Restore it, or re-enter those tokens/keys.");
            _healthSpClient?.Dispose();
            _healthSpClient = null;
            _spHealth = SpHealth.Unknown;
            _joplinHealth = SpHealth.Unknown;
            _googleHealth = SpHealth.Unknown;
            _beeperHealth = SpHealth.Unknown;
            foreach (var probe in new[] { _homeAssistantProbe, _sonarrProbe, _radarrProbe })
            {
                probe.Health = SpHealth.Unknown;
                probe.FailureStreak = 0;
            }
            _telegramHealth = SpHealth.Unknown;
            _aiHealth = SpHealth.Unknown;
            _whisperAsrHealth = SpHealth.Unknown;
            _spFailureStreak = 0;
            _joplinFailureStreak = 0;
            _googleFailureStreak = 0;
            _beeperFailureStreak = 0;
            _telegramFailureStreak = 0;
            _aiFailureStreak = 0;
            _whisperAsrFailureStreak = 0;
            _captureTag = new CaptureTagResolver(_config.SuperProductivity, _log);
            _classifier.Dispose();
            _classifier = new AiTaskClassifier(_config.AiClassifier, _log);
            ConfigureHealthTimer();
            ConfigureOutboxTimer();
            ConfigureUpdateTimer();
            await StopServerAsync();
            await StartServerAsync();
            Notify("Config reloaded", StatusLine(), NotifyKind.Info);
        }
        catch (Exception ex)
        {
            _log.Error("Failed to reload config", ex);
            Notify("Config reload failed", ex.Message, NotifyKind.Error);
        }
    }

    // ---- health check -----------------------------------------------

    /// <param name="forceRun">Bypasses the "listener must be running" gate without triggering
    /// the individual pop-up notification <paramref name="manual"/> normally would — used by
    /// <see cref="RunAllConnectionsTestAsync"/> so "Test all connections" always probes SP.</param>
    private async Task RunHealthCheckAsync(bool manual, bool forceRun = false)
    {
        if (!manual && !forceRun && (_healthCheckInFlight || _server?.IsRunning != true)) return;
        _healthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                var sp = _healthSpClient ??= new SuperProductivityClient(_config.SuperProductivity);
                message = await sp.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _spHealth;
            _spHealth = state;
            _lastChecks["Super Productivity"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _spFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Super Productivity connection restored — {message}"
                        : $"Super Productivity reachable — {message}");
                else
                    _log.Warn($"Super Productivity unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Super Productivity unreachable", message, NotifyKind.Warning);
                // Without SuperSync this attempt just fails (SP is the thing that's down); with it,
                // it would file a task every time SP is simply closed.
                if (!SuperSyncClient.IsConfigured(_config.SuperProductivity.SuperSync))
                    _ = CreateOutageTaskAsync("Super Productivity", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Super Productivity" : "Super Productivity — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _healthCheckInFlight = false;
        }
    }

    /// <summary>Only runs when an auth token is configured — with none set there's nothing
    /// useful to probe, and Joplin may not even be installed.</summary>
    private async Task RunJoplinHealthCheckAsync(bool manual)
    {
        if (!_config.Joplin.Enabled || string.IsNullOrWhiteSpace(_config.Joplin.AuthToken))
        {
            if (manual) Notify("Joplin", _config.Joplin.Enabled ? "No auth token set — nothing to test." : "Joplin is disabled.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _joplinHealthCheckInFlight) return;
        _joplinHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                using var joplin = new JoplinClient(_config.Joplin);
                message = await joplin.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _joplinHealth;
            _joplinHealth = state;
            _lastChecks["Joplin"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _joplinFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Joplin connection restored — {message}"
                        : $"Joplin reachable — {message}");
                else
                    _log.Warn($"Joplin unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Joplin unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("Joplin", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Joplin" : "Joplin — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _joplinHealthCheckInFlight = false;
        }
    }

    /// <summary>Only runs once connected — with no refresh token there's nothing to probe.</summary>
    private async Task RunGoogleCalendarHealthCheckAsync(bool manual)
    {
        if (!_config.GoogleCalendar.Enabled || string.IsNullOrWhiteSpace(_config.GoogleCalendar.RefreshToken))
        {
            if (manual) Notify("Google Calendar", _config.GoogleCalendar.Enabled ? "Not connected — run Connect… first." : "Google Calendar is disabled.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _googleHealthCheckInFlight) return;
        _googleHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                using var google = new GoogleCalendarClient(_config.GoogleCalendar);
                message = await google.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _googleHealth;
            _googleHealth = state;
            _lastChecks["Google Calendar"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _googleFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Google Calendar connection restored — {message}"
                        : $"Google Calendar reachable — {message}");
                else
                    _log.Warn($"Google Calendar unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Google Calendar unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("Google Calendar", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Google Calendar" : "Google Calendar — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _googleHealthCheckInFlight = false;
        }
    }

    /// <summary>Only runs when an API token is configured.</summary>
    private async Task RunBeeperHealthCheckAsync(bool manual)
    {
        if (!_config.Beeper.Enabled || string.IsNullOrWhiteSpace(_config.Beeper.ApiToken))
        {
            if (manual) Notify("Beeper", _config.Beeper.Enabled ? "No API token set — nothing to test." : "Beeper is disabled.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _beeperHealthCheckInFlight) return;
        _beeperHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                using var beeper = new BeeperClient(_config.Beeper);
                message = await beeper.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _beeperHealth;
            _beeperHealth = state;
            _lastChecks["Beeper"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _beeperFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Beeper connection restored — {message}"
                        : $"Beeper reachable — {message}");
                else
                    _log.Warn($"Beeper unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Beeper unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("Beeper", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Beeper" : "Beeper — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _beeperHealthCheckInFlight = false;
        }
    }

    private Task RunHomeAssistantHealthCheckAsync(bool manual) => RunProbeAsync("Home Assistant", _homeAssistantProbe, manual,
        !_config.HomeAssistant.Enabled ? "Home Assistant is disabled." : string.IsNullOrWhiteSpace(_config.HomeAssistant.AccessToken) ? "No access token set — nothing to test." : null,
        async () =>
        {
            using var ha = new HomeAssistantClient(_config.HomeAssistant);
            return await ha.TestAsync();
        });

    private Task RunSonarrHealthCheckAsync(bool manual) => RunProbeAsync("Sonarr", _sonarrProbe, manual,
        !_config.Sonarr.Enabled ? "Sonarr is disabled." : string.IsNullOrWhiteSpace(_config.Sonarr.ApiKey) ? "No API key set — nothing to test." : null,
        async () =>
        {
            using var arr = new ArrClient(_config.Sonarr, ArrClient.Kind.Series);
            return await arr.TestAsync();
        });

    private Task RunRadarrHealthCheckAsync(bool manual) => RunProbeAsync("Radarr", _radarrProbe, manual,
        !_config.Radarr.Enabled ? "Radarr is disabled." : string.IsNullOrWhiteSpace(_config.Radarr.ApiKey) ? "No API key set — nothing to test." : null,
        async () =>
        {
            using var arr = new ArrClient(_config.Radarr, ArrClient.Kind.Movie);
            return await arr.TestAsync();
        });

    /// <summary>Same flow as the per-service checks above (state change logging, outage threshold,
    /// manual pop-up), shared so each new integration only supplies its probe. <paramref name="notConfigured"/>
    /// non-null means there's no credential yet — nothing is probed.</summary>
    private async Task RunProbeAsync(string name, Probe probe, bool manual, string? notConfigured, Func<Task<string>> test)
    {
        if (notConfigured is not null)
        {
            if (manual) Notify(name, notConfigured, NotifyKind.Error, force: true);
            return;
        }
        if (!manual && probe.InFlight) return;
        probe.InFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                message = await test();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = probe.Health;
            probe.Health = state;
            _lastChecks[name] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref probe.FailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"{name} connection restored — {message}"
                        : $"{name} reachable — {message}");
                else
                    _log.Warn($"{name} unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify($"{name} unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync(name, message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? name : $"{name} — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            probe.InFlight = false;
        }
    }

    /// <summary>Only runs while Telegram is enabled with a bot token set.</summary>
    private async Task RunTelegramHealthCheckAsync(bool manual)
    {
        if (!_config.Telegram.Enabled || string.IsNullOrWhiteSpace(_config.Telegram.BotToken))
        {
            if (manual) Notify("Telegram", _config.Telegram.Enabled ? "No bot token set — nothing to test." : "Telegram is disabled.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _telegramHealthCheckInFlight) return;
        _telegramHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                using var telegram = new TelegramClient(_config.Telegram);
                message = await telegram.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _telegramHealth;
            _telegramHealth = state;
            _lastChecks["Telegram"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _telegramFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Telegram connection restored — {message}"
                        : $"Telegram reachable — {message}");
                else
                    _log.Warn($"Telegram unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Telegram unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("Telegram", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Telegram" : "Telegram — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _telegramHealthCheckInFlight = false;
        }
    }

    /// <summary>Only runs while Whisper ASR webservice is enabled.</summary>
    private async Task RunWhisperAsrHealthCheckAsync(bool manual)
    {
        if (!_config.WhisperAsr.Enabled)
        {
            if (manual) Notify("Whisper ASR", "Disabled — nothing to test.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _whisperAsrHealthCheckInFlight) return;
        _whisperAsrHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                using var whisperAsr = new WhisperAsrClient(_config.WhisperAsr);
                message = await whisperAsr.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _whisperAsrHealth;
            _whisperAsrHealth = state;
            _lastChecks["Whisper"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _whisperAsrFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"Whisper ASR connection restored — {message}"
                        : $"Whisper ASR reachable — {message}");
                else
                    _log.Warn($"Whisper ASR unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("Whisper ASR unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("Whisper ASR", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "Whisper ASR" : "Whisper ASR — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _whisperAsrHealthCheckInFlight = false;
        }
    }

    /// <summary>Checks GitHub for a newer release. Unlike the other checks here, a manual click
    /// always runs even while automatic checking (<see cref="AppConfig.CheckForUpdates"/>) is
    /// off — there's no credential gate, it's just a GitHub API call. Re-notifies only on the
    /// transition into "an update exists", not on every recheck while one still does.</summary>
    private async Task RunUpdateCheckAsync(bool manual)
    {
        if (!manual && !_config.CheckForUpdates) return;
        if (!manual && _updateCheckInFlight) return;
        _updateCheckInFlight = true;
        try
        {
            UpdateChecker.UpdateInfo? found;
            try
            {
                using var checker = new UpdateChecker();
                found = await checker.CheckAsync();
            }
            catch (Exception ex) when (ex is UpdateCheckException or HttpRequestException or TaskCanceledException)
            {
                _log.Warn($"Update check failed: {ex.Message}");
                if (manual) Notify("Check for updates", $"Couldn't check: {ex.Message}", NotifyKind.Error, force: true);
                return;
            }

            var wasKnown = _updateAvailable is not null;
            if (found?.Version != _updateAvailable?.Version) _downloadedUpdatePath = null;
            _updateAvailable = found;

            if (found is not null && !wasKnown)
            {
                _log.Info($"Update available: v{found.Version}");
                Notify("Update available", $"Index2SP v{found.Version} is available — see the tray menu.", NotifyKind.Info,
                    actionLabel: found.AssetUrl is not null ? "Download" : null,
                    action: found.AssetUrl is not null ? () => _ = DownloadUpdateAsync(found) : null);
                RefreshTray();
            }
            else if (found is null && wasKnown)
            {
                RefreshTray();
            }

            if (manual)
                Notify(found is not null ? "Update available" : "Check for updates",
                    found is not null ? $"v{found.Version} is available." : $"You're up to date (v{AppInfo.Version}).",
                    NotifyKind.Info, force: true,
                    actionLabel: found?.AssetUrl is not null ? "Download" : null,
                    action: found?.AssetUrl is not null ? () => _ = DownloadUpdateAsync(found) : null);
        }
        finally
        {
            _updateCheckInFlight = false;
        }
    }

    /// <summary>Downloads the release asset for this platform to a temp file. Doesn't install
    /// anything — <see cref="LaunchDownloadedUpdate"/> is a separate, explicit step.</summary>
    private async Task DownloadUpdateAsync(UpdateChecker.UpdateInfo update)
    {
        if (_updateDownloadInFlight) return;
        _updateDownloadInFlight = true;
        _updateDownloadPercent = null;
        RebuildMenu();

        // notify-send can't have its body text updated in place without a replace-id dance this
        // app doesn't do elsewhere, so the live progress notification always uses our own toast,
        // bypassing Notifier — and only when the user hasn't turned notifications off.
        var progressToast = _config.Notifications
            ? ToastWindow.ShowPersistent("Downloading update", $"v{update.Version} — 0%", NotifyKind.Info)
            : null;
        try
        {
            using var checker = new UpdateChecker();
            _log.Info($"Downloading update v{update.Version}…");
            var progress = new Progress<int>(pct =>
            {
                _updateDownloadPercent = pct;
                RebuildMenu();
                progressToast?.UpdateBody($"v{update.Version} — {pct}%");
            });
            var path = await checker.DownloadAssetAsync(update, progress);
            _downloadedUpdatePath = path;
            _log.Info($"Downloaded update to {path}");
            progressToast?.Dismiss();
            progressToast = null;
            Notify("Update ready", $"v{update.Version} downloaded — open the tray menu to install.", NotifyKind.Info, force: true);
        }
        catch (Exception ex) when (ex is UpdateCheckException or HttpRequestException or TaskCanceledException or IOException)
        {
            _log.Error("Update download failed", ex);
            progressToast?.Dismiss();
            progressToast = null;
            Notify("Download failed", ex.Message, NotifyKind.Error, force: true);
        }
        finally
        {
            progressToast?.Dismiss();
            _updateDownloadInFlight = false;
            _updateDownloadPercent = null;
            RebuildMenu();
        }
    }

    /// <summary>
    /// Windows: launches the downloaded installer normally — its own click-through UI still
    /// applies, this just saves the trip to a browser. Since it may need to overwrite the running
    /// exe, quits Index2SP right after handing off to it.
    /// Linux: there's no unattended installer, so this extracts the tarball and opens the folder
    /// so the user runs ./install.sh themselves, the same manual step as a browser download would
    /// have needed anyway.
    /// </summary>
    private void LaunchDownloadedUpdate()
    {
        if (_downloadedUpdatePath is not { } path || !File.Exists(path))
        {
            Notify("Update", "Nothing downloaded yet.", NotifyKind.Error, force: true);
            return;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                _log.Info($"Launched update installer: {path}");
                _ = QuitAsync();
            }
            else
            {
                var dir = ExtractLinuxUpdateTarball(path);
                _log.Info($"Extracted update to {dir}");
                OpenPath(dir);
            }
        }
        catch (Exception ex)
        {
            _log.Error("Couldn't launch the downloaded update", ex);
            Notify("Couldn't launch update", ex.Message, NotifyKind.Error, force: true);
        }
    }

    /// <summary>Extracts a downloaded .tar.gz next to itself (stripping the extension) via the
    /// system `tar` — universally available on Linux, and already what the tarball itself was
    /// built with, so no extra dependency for what's a one-off convenience extraction.</summary>
    private static string ExtractLinuxUpdateTarball(string tarGzPath)
    {
        var dir = tarGzPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            ? tarGzPath[..^".tar.gz".Length]
            : tarGzPath + "-extracted";
        Directory.CreateDirectory(dir);

        using var proc = Process.Start(new ProcessStartInfo("tar")
        {
            ArgumentList = { "-xzf", tarGzPath, "-C", dir },
            UseShellExecute = false,
            RedirectStandardError = true,
        }) ?? throw new IOException("Could not start tar.");
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new IOException($"tar exited {proc.ExitCode}: {proc.StandardError.ReadToEnd()}");

        return dir;
    }

    /// <summary>Only runs while the AI classifier is enabled and its selected provider has a
    /// credential set.</summary>
    private async Task RunAiHealthCheckAsync(bool manual)
    {
        if (!_config.AiClassifier.Enabled)
        {
            if (manual) Notify("AI classifier", "Disabled — nothing to test.", NotifyKind.Error, force: true);
            return;
        }
        if (!manual && _aiHealthCheckInFlight) return;
        _aiHealthCheckInFlight = true;
        try
        {
            SpHealth state;
            string message;
            try
            {
                message = await _classifier.TestAsync();
                state = SpHealth.Ok;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                state = SpHealth.Unreachable;
            }

            var prev = _aiHealth;
            _aiHealth = state;
            _lastChecks["AI classifier"] = (message, DateTimeOffset.UtcNow);
            var outage = CrossedOutageThreshold(state, ref _aiFailureStreak);

            if (state != prev)
            {
                if (state == SpHealth.Ok)
                    _log.Info(prev == SpHealth.Unreachable
                        ? $"AI classifier connection restored — {message}"
                        : $"AI classifier reachable — {message}");
                else
                    _log.Warn($"AI classifier unreachable — {message}");

                RefreshTray();
            }

            if (!manual && outage)
            {
                Notify("AI classifier unreachable", message, NotifyKind.Warning);
                _ = CreateOutageTaskAsync("AI classifier", message);
            }

            if (manual)
                Notify(state == SpHealth.Ok ? "AI classifier" : "AI classifier — not reachable",
                    message, state == SpHealth.Ok ? NotifyKind.Info : NotifyKind.Error, force: true);
        }
        finally
        {
            _aiHealthCheckInFlight = false;
        }
    }

    /// <summary>Probes every configured destination (SP always; Joplin/Google Calendar/Beeper/AI
    /// classifier only when a credential is set) and shows one combined result instead of
    /// several separate pop-ups.</summary>
    private async Task RunAllConnectionsTestAsync()
    {
        var joplinEnabled = _config.Joplin.Enabled && !string.IsNullOrWhiteSpace(_config.Joplin.AuthToken);
        var googleEnabled = _config.GoogleCalendar.Enabled && !string.IsNullOrWhiteSpace(_config.GoogleCalendar.RefreshToken);
        var beeperEnabled = _config.Beeper.Enabled && !string.IsNullOrWhiteSpace(_config.Beeper.ApiToken);
        var homeEnabled = _config.HomeAssistant.Enabled && !string.IsNullOrWhiteSpace(_config.HomeAssistant.AccessToken);
        var sonarrEnabled = _config.Sonarr.Enabled && !string.IsNullOrWhiteSpace(_config.Sonarr.ApiKey);
        var radarrEnabled = _config.Radarr.Enabled && !string.IsNullOrWhiteSpace(_config.Radarr.ApiKey);

        // Independent probes — run them together instead of waiting on each in turn.
        await Task.WhenAll(
            RunHealthCheckAsync(manual: false, forceRun: true),
            joplinEnabled ? RunJoplinHealthCheckAsync(manual: false) : Task.CompletedTask,
            googleEnabled ? RunGoogleCalendarHealthCheckAsync(manual: false) : Task.CompletedTask,
            beeperEnabled ? RunBeeperHealthCheckAsync(manual: false) : Task.CompletedTask,
            _config.Telegram.Enabled ? RunTelegramHealthCheckAsync(manual: false) : Task.CompletedTask,
            _config.AiClassifier.Enabled ? RunAiHealthCheckAsync(manual: false) : Task.CompletedTask,
            _config.WhisperAsr.Enabled ? RunWhisperAsrHealthCheckAsync(manual: false) : Task.CompletedTask,
            homeEnabled ? RunHomeAssistantHealthCheckAsync(manual: false) : Task.CompletedTask,
            sonarrEnabled ? RunSonarrHealthCheckAsync(manual: false) : Task.CompletedTask,
            radarrEnabled ? RunRadarrHealthCheckAsync(manual: false) : Task.CompletedTask);

        var lines = new List<string> { $"Super Productivity: {DescribeHealth(_spHealth)}" };
        var allOk = _spHealth == SpHealth.Ok;

        if (joplinEnabled)
        {
            lines.Add($"Joplin: {DescribeHealth(_joplinHealth)}");
            allOk &= _joplinHealth == SpHealth.Ok;
        }

        if (googleEnabled)
        {
            lines.Add($"Google Calendar: {DescribeHealth(_googleHealth)}");
            allOk &= _googleHealth == SpHealth.Ok;
        }

        if (beeperEnabled)
        {
            lines.Add($"Beeper: {DescribeHealth(_beeperHealth)}");
            allOk &= _beeperHealth == SpHealth.Ok;
        }

        foreach (var (label, shown, probe) in new[]
        {
            ("Home Assistant", homeEnabled, _homeAssistantProbe),
            ("Sonarr", sonarrEnabled, _sonarrProbe),
            ("Radarr", radarrEnabled, _radarrProbe),
        })
        {
            if (!shown) continue;
            lines.Add($"{label}: {DescribeHealth(probe.Health)}");
            allOk &= probe.Health == SpHealth.Ok;
        }

        if (_config.Telegram.Enabled)
        {
            lines.Add($"Telegram: {DescribeHealth(_telegramHealth)}");
            allOk &= _telegramHealth == SpHealth.Ok;
        }

        if (_config.AiClassifier.Enabled)
        {
            lines.Add($"AI classifier ({DescribeProvider(_config.AiClassifier.Provider)}): {DescribeHealth(_aiHealth)}");
            allOk &= _aiHealth == SpHealth.Ok;
        }

        if (_config.WhisperAsr.Enabled)
        {
            lines.Add($"Whisper ASR: {DescribeHealth(_whisperAsrHealth)}");
            allOk &= _whisperAsrHealth == SpHealth.Ok;
        }

        Notify(allOk ? "All connections OK" : "Some connections failed",
            string.Join("\n", lines), allOk ? NotifyKind.Info : NotifyKind.Error, force: true);
    }

    private static string DescribeHealth(SpHealth health) => health switch
    {
        SpHealth.Ok => "reachable",
        SpHealth.Unreachable => "unreachable",
        _ => "not checked",
    };

    /// <summary>
    /// Best-effort Super Productivity task for a destination going down, fired once per
    /// reachable/unknown → unreachable transition (not on every recheck while it stays down).
    /// If Super Productivity itself is the one that's unreachable, this attempt simply fails and
    /// logs — same as any other outage — there's no special-casing needed.
    /// </summary>
    /// <summary>Updates <paramref name="failureStreak"/> for this probe result and reports
    /// whether it just reached <see cref="AppConfig.OutageFailureThreshold"/> consecutive
    /// failures — the single moment an outage notification/task should fire for this streak, not
    /// every check afterward while it stays down.</summary>
    private bool CrossedOutageThreshold(SpHealth state, ref int failureStreak)
    {
        failureStreak = state == SpHealth.Unreachable ? failureStreak + 1 : 0;
        return failureStreak == _config.OutageFailureThreshold;
    }

    private async Task CreateOutageTaskAsync(string name, string message)
    {
        try
        {
            var task = new SpTaskRequest
            {
                Title = $"Index2SP: {name} unreachable",
                Notes = $"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\n\n{message}",
            };
            using var sp = new SuperProductivityClient(_config.SuperProductivity);
            var result = await sp.CreateTaskAsync(task, CancellationToken.None);
            _log.Info($"Outage task created in Super Productivity{(result.TaskId is null ? "" : $" ({result.TaskId})")} for {name}");
        }
        catch (Exception ex) when (ex is SpApiException or HttpRequestException or TaskCanceledException)
        {
            _log.Warn($"Could not create outage task for \"{name} unreachable\": {ex.Message}");
        }
    }

    // ---- outbox retry ----------------------------------------------

    private async Task FlushOutboxAsync()
    {
        if (_outboxFlushInFlight) return;
        _outboxFlushInFlight = true;
        try
        {
            await _outbox.FlushAsync(_config.SuperProductivity, _captureTag, _config.OutboxMaxAttempts);
        }
        catch (Exception ex)
        {
            _log.Warn($"Outbox flush error: {ex.Message}");
        }
        finally
        {
            _outboxFlushInFlight = false;
            RebuildMenu();
        }
    }

    private void OnOutboxDelivered(string title, string? taskId) => Dispatcher.UIThread.Post(() =>
    {
        _timeline.ResolveQueued(title);
        _created++;
        RebuildMenu();
        Notify("Queued task delivered", title, NotifyKind.Info);
    });

    private void OnOutboxFailed(string title, string error) => Dispatcher.UIThread.Post(() =>
    {
        _timeline.ResolveQueued(title, error);
        _failed++;
        RebuildMenu();
        Notify("Queued task gave up", $"{title}\n{error}", NotifyKind.Error, force: true);
    });

    // ---- default project / tags -------------------------------------

    /// <summary>Reloads every pick list in the menu. Each source loads on its own, so one that is
    /// down, slow or misconfigured never keeps the others from updating.</summary>
    private async Task RefreshListsAsync(bool notifyOnError)
    {
        async Task LoadAsync(string what, bool configured, Func<Task> load)
        {
            if (!configured) return;
            try { await load(); }
            catch (Exception ex)
            {
                _log.Warn($"Couldn't load {what}: {ex.Message}");
                if (notifyOnError) Notify($"Couldn't load {what}", ex.Message, NotifyKind.Error);
            }
        }

        var ai = _config.AiClassifier;
        await Task.WhenAll(
            LoadAsync("projects", true, async () =>
            {
                using var sp = new SuperProductivityClient(_config.SuperProductivity);
                _projects = await sp.GetProjectsAsync();
            }),
            LoadAsync("tags", true, async () =>
            {
                using var sp = new SuperProductivityClient(_config.SuperProductivity);
                _tags = await sp.GetTagsAsync();
            }),
            LoadAsync("Joplin notebooks/tags", _config.Joplin.Enabled && !string.IsNullOrWhiteSpace(_config.Joplin.AuthToken), async () =>
            {
                using var joplin = new JoplinClient(_config.Joplin);
                _notebooks = await joplin.GetFoldersAsync();
                _joplinTags = await joplin.GetTagsAsync();
            }),
            LoadAsync("Google calendars", _config.GoogleCalendar.Enabled && !string.IsNullOrWhiteSpace(_config.GoogleCalendar.RefreshToken), async () =>
            {
                using var google = new GoogleCalendarClient(_config.GoogleCalendar);
                _calendars = await google.GetCalendarsAsync();
            }),
            // Unconditional — a local Ollama server has no credential to gate on, and skipping this
            // when nothing's configured yet left the model list unable to populate on first setup.
            LoadAsync("Ollama models", true, async () =>
            {
                using var ollama = new OllamaClient(ai.OllamaBaseUrl, ai.TimeoutSeconds);
                _ollamaModels = await ollama.GetModelsAsync();
                _log.Info($"Ollama at {ai.OllamaBaseUrl} has {_ollamaModels.Count} model(s): {string.Join(", ", _ollamaModels.Select(x => x.Id))}");
            }),
            LoadAsync("Claude models", !string.IsNullOrWhiteSpace(ai.ApiKey), async () => _claudeModels = await _classifier.ListClaudeModelsAsync()),
            LoadAsync("Gemini models", !string.IsNullOrWhiteSpace(ai.GeminiApiKey), async () => _geminiModels = await _classifier.ListGeminiModelsAsync()));

        RebuildMenu();
    }

    private void SetDefaultProject(string id, string label)
    {
        _config.SuperProductivity.ProjectId = id;
        SaveConfig(id.Length == 0 ? "default project cleared (inbox)" : $"default project = \"{label}\" [{id}]");
        Notify("Default project updated",
            id.Length == 0 ? "New tasks go to the inbox." : $"New tasks → {label}", NotifyKind.Info);
    }

    private void SetDefaultPriority(int value, string label)
    {
        _config.SuperProductivity.DefaultPriority = value;
        SaveConfig($"default priority = {label}");
    }

    private void SetShoppingProject(string id, string label)
    {
        _config.SuperProductivity.ShoppingProjectId = id;
        SaveConfig(id.Length == 0
            ? "shopping project override cleared"
            : $"shopping project = \"{label}\" [{id}]");
        Notify("Shopping project updated",
            id.Length == 0 ? "Shopping items use the AI classifier's own pick." : $"Shopping items → {label}",
            NotifyKind.Info);
    }

    private void ToggleDefaultTag(string id, string label)
    {
        var tags = _config.SuperProductivity.TagIds ??= new List<string>();
        var removed = tags.Remove(id);
        if (!removed) tags.Add(id);
        SaveConfig(removed ? $"removed default tag \"{label}\"" : $"added default tag \"{label}\"");
    }

    // ---- AI classifier / Joplin ---------------------------------------

    private void ToggleAiEnabled()
    {
        var cfg = _config.AiClassifier;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"AI classifier {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetApiKeyAsync()
    {
        var value = await InputDialog.ShowAsync("Anthropic API key",
            "Paste a new Anthropic API key. Leave blank to keep the current one.\n" +
            "Get one at console.anthropic.com.");
        if (value is null || value.Trim().Length == 0) return;

        _config.AiClassifier.ApiKey = value.Trim();
        SaveConfig("AI classifier API key updated");
    }

    private void SetAiModel(string id, string label)
    {
        _config.AiClassifier.Model = id;
        SaveConfig($"AI classifier model = {label}");
    }

    private void SetAiProvider(string id, string label)
    {
        _config.AiClassifier.Provider = id;
        if (_config.AiClassifier.FallbackProvider == id) _config.AiClassifier.FallbackProvider = "";
        SaveConfig($"AI classifier provider = {label}");
    }

    private void SetAiFallbackProvider(string id, string label)
    {
        _config.AiClassifier.FallbackProvider = id;
        SaveConfig($"AI classifier fallback provider = {label}");
    }

    private async Task SetGeminiApiKeyAsync()
    {
        var value = await InputDialog.ShowAsync("Google Gemini API key",
            "Paste a Gemini API key from aistudio.google.com/apikey.\nLeave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.AiClassifier.GeminiApiKey = value.Trim();
        SaveConfig("Gemini API key updated");
    }

    private void SetGeminiModel(string id, string label)
    {
        _config.AiClassifier.GeminiModel = id;
        SaveConfig($"Gemini model = {label}");
    }

    private async Task SetOpenAiApiKeyAsync()
    {
        var value = await InputDialog.ShowAsync("OpenAI API key",
            "Paste an API key from platform.openai.com/api-keys.\nLeave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.AiClassifier.OpenAiApiKey = value.Trim();
        SaveConfig("OpenAI API key updated");
    }

    private void SetOpenAiModel(string id, string label)
    {
        _config.AiClassifier.OpenAiModel = id;
        SaveConfig($"OpenAI model = {label}");
    }

    private async Task SetOllamaBaseUrlAsync()
    {
        var value = await InputDialog.ShowAsync("Ollama server URL",
            "Paste the base URL of your Ollama server, e.g. http://127.0.0.1:11434.\n" +
            "Leave blank to keep the current one.", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        _config.AiClassifier.OllamaBaseUrl = value.Trim();
        SaveConfig("Ollama server URL updated");
        _ = RefreshListsAsync(notifyOnError: true);
    }

    private void SetOllamaModel(string id, string label)
    {
        _config.AiClassifier.OllamaModel = id;
        SaveConfig($"Ollama model = {label}");
    }

    private void ToggleRequireTags()
    {
        var cfg = _config.AiClassifier;
        cfg.RequireTags = !cfg.RequireTags;
        SaveConfig($"AI classifier require-at-least-one-tag {(cfg.RequireTags ? "enabled" : "disabled")}");
    }

    private void ToggleAlwaysAddDefaultTag()
    {
        var cfg = _config.AiClassifier;
        cfg.AlwaysAddDefaultTag = !cfg.AlwaysAddDefaultTag;
        SaveConfig($"AI classifier always-add-default-tag {(cfg.AlwaysAddDefaultTag ? "enabled" : "disabled")}");
    }

    private void ToggleExclusiveRouting()
    {
        var cfg = _config.AiClassifier;
        cfg.ExclusiveRouting = !cfg.ExclusiveRouting;
        SaveConfig($"AI classifier exclusive routing {(cfg.ExclusiveRouting ? "enabled" : "disabled")}");
    }

    private void ToggleJoplinEnabled()
    {
        var cfg = _config.Joplin;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Joplin notes {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetJoplinTokenAsync()
    {
        var value = await InputDialog.ShowAsync("Joplin auth token",
            "Paste the Web Clipper auth token from Joplin → Tools → Options → Web Clipper.\n" +
            "Leave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.Joplin.AuthToken = value.Trim();
        SaveConfig("Joplin auth token updated");
    }

    private void SetJoplinNotebook(string id, string label)
    {
        _config.Joplin.NotebookId = id;
        SaveConfig(id.Length == 0 ? "Joplin default notebook cleared" : $"Joplin default notebook = \"{label}\" [{id}]");
    }

    private void ToggleJoplinDefaultTag(string id, string label)
    {
        var tagIds = _config.Joplin.DefaultTagIds ??= new List<string>();
        var removed = tagIds.Remove(id);
        if (!removed) tagIds.Add(id);
        SaveConfig(removed ? $"removed Joplin default tag \"{label}\"" : $"added Joplin default tag \"{label}\"");
    }

    // ---- Google Calendar ------------------------------------------

    private void ToggleGoogleCalendarEnabled()
    {
        var cfg = _config.GoogleCalendar;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Google Calendar {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetGoogleClientIdAsync()
    {
        var value = await InputDialog.ShowAsync("Google OAuth client ID",
            "Paste the client ID from a Google Cloud \"Desktop app\" OAuth client\n" +
            "(console.cloud.google.com → APIs & Services → Credentials).\n" +
            "Leave blank to keep the current one.", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        _config.GoogleCalendar.ClientId = value.Trim();
        SaveConfig("Google Calendar client ID updated");
    }

    private async Task SetGoogleClientSecretAsync()
    {
        var value = await InputDialog.ShowAsync("Google OAuth client secret",
            "Paste the client secret from the same OAuth client.\nLeave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.GoogleCalendar.ClientSecret = value.Trim();
        SaveConfig("Google Calendar client secret updated");
    }

    private async Task ConnectGoogleCalendarAsync()
    {
        var cfg = _config.GoogleCalendar;
        if (string.IsNullOrWhiteSpace(cfg.ClientId) || string.IsNullOrWhiteSpace(cfg.ClientSecret))
        {
            Notify("Google Calendar", "Set a client ID and client secret first.", NotifyKind.Error, force: true);
            return;
        }

        Notify("Google Calendar", "Opening your browser to sign in…", NotifyKind.Info, force: true);
        try
        {
            var result = await GoogleOAuthAuthorizer.AuthorizeAsync(cfg.ClientId, cfg.ClientSecret, CancellationToken.None);
            cfg.RefreshToken = result.RefreshToken;
            SaveConfig("Google Calendar connected");
            Notify("Google Calendar connected", "You're signed in.", NotifyKind.Info, force: true);
            _ = RefreshListsAsync(notifyOnError: false);
        }
        catch (Exception ex)
        {
            _log.Error("Google Calendar sign-in failed", ex);
            Notify("Google Calendar sign-in failed", ex.Message, NotifyKind.Error, force: true);
        }
    }

    private void DisconnectGoogleCalendar()
    {
        _config.GoogleCalendar.RefreshToken = "";
        _googleHealth = SpHealth.Unknown;
        _calendars = Array.Empty<SpNamedItem>();
        SaveConfig("Google Calendar disconnected");
        Notify("Google Calendar", "Disconnected.", NotifyKind.Info);
    }

    private void SetGoogleCalendarId(string id, string label)
    {
        _config.GoogleCalendar.CalendarId = id;
        SaveConfig($"Google Calendar default calendar = \"{label}\" [{id}]");
    }

    // ---- Beeper -----------------------------------------------------

    private void ToggleBeeperEnabled()
    {
        var cfg = _config.Beeper;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Beeper messages {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetBeeperTokenAsync()
    {
        var value = await InputDialog.ShowAsync("Beeper API token",
            "Paste a personal access token from Beeper Desktop's API/developer settings\n" +
            "(needs read + write scope). Leave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.Beeper.ApiToken = value.Trim();
        SaveConfig("Beeper API token updated");
    }

    // ---- Telegram -------------------------------------------------------

    private void ToggleTelegramEnabled()
    {
        var cfg = _config.Telegram;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Telegram bot {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetTelegramBotTokenAsync()
    {
        var value = await InputDialog.ShowAsync("Telegram bot token",
            "Paste a bot token from @BotFather, e.g. 123456789:AAF...\n" +
            "Leave blank to keep the current one.");
        if (value is null || value.Trim().Length == 0) return;

        _config.Telegram.BotToken = value.Trim();
        SaveConfig("Telegram bot token updated");
    }

    // ---- Whisper ASR webservice ---------------------------------------

    private void ToggleWhisperAsrEnabled()
    {
        var cfg = _config.WhisperAsr;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Whisper transcription {(cfg.Enabled ? "enabled" : "disabled")}");
        if (cfg.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private void SetWhisperAsrMode(string mode)
    {
        _config.WhisperAsr.Mode = mode;
        SaveConfig($"Whisper transcription mode set to {mode}");
        if (_config.WhisperAsr.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private void SetWhisperAsrModel(string model)
    {
        _config.WhisperAsr.Model = model;
        SaveConfig($"Whisper model set to {model}");
        if (_config.WhisperAsr.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private async Task SetWhisperAsrCustomModelAsync()
    {
        var value = await InputDialog.ShowAsync("Whisper model",
            "Enter a standard model name (e.g. 'tiny.en', 'base.en', 'small.en', 'medium')\n" +
            "or an absolute path to a local GGML .bin file.\n" +
            $"Current: {_config.WhisperAsr.Model}", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        var trimmed = value.Trim();
        if (File.Exists(trimmed))
        {
            _config.WhisperAsr.ModelPath = trimmed;
            _config.WhisperAsr.Model = Path.GetFileNameWithoutExtension(trimmed);
        }
        else
        {
            _config.WhisperAsr.ModelPath = "";
            _config.WhisperAsr.Model = trimmed;
        }
        SaveConfig($"Whisper model updated to {_config.WhisperAsr.Model}");
        if (_config.WhisperAsr.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private async Task SetWhisperAsrEndpointAsync()
    {
        var value = await InputDialog.ShowAsync("Whisper ASR server URL",
            "Enter the URL of your onerahmet/openai-whisper-asr-webservice container, e.g. http://127.0.0.1:9000 or http://localhost:9000.\n" +
            $"Current: {_config.WhisperAsr.BaseUrl}", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        var trimmed = value.Trim().TrimEnd('/');
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var (host, port) = AppConfig.ParseEndpoint(trimmed, 9000);
            trimmed = $"http://{host}:{port}";
        }

        _config.WhisperAsr.BaseUrl = trimmed;
        SaveConfig("Whisper ASR server URL updated");
        _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private void SetWhisperAsrLanguage(string language)
    {
        _config.WhisperAsr.Language = language;
        SaveConfig(string.IsNullOrWhiteSpace(language) ? "Whisper ASR language cleared (auto-detect)" : $"Whisper ASR language = {language}");
    }

    private async Task SetWhisperAsrLanguageAsync()
    {
        var value = await InputDialog.ShowAsync("Whisper ASR language",
            "Spoken language code to request (e.g. 'en', 'es', 'de').\n" +
            "Leave blank for automatic language detection.", masked: false);
        if (value is null) return;

        SetWhisperAsrLanguage(value.Trim());
    }

    private NativeMenu BuildWhisperAsrProtocolSubmenu()
    {
        var m = new NativeMenu();
        var current = (_config.WhisperAsr.Format ?? "auto").ToLowerInvariant();

        var autoItem = new NativeMenuItem("Auto-detect (recommended)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current == "auto",
        };
        autoItem.Click += (_, _) => SetWhisperAsrFormat("auto");
        m.Add(autoItem);

        var openaiItem = new NativeMenuItem("OpenAI / Parakeet (/v1/audio/transcriptions)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current == "openai",
        };
        openaiItem.Click += (_, _) => SetWhisperAsrFormat("openai");
        m.Add(openaiItem);

        var asrItem = new NativeMenuItem("Whisper ASR webservice (/asr)")
        {
            ToggleType = NativeMenuItemToggleType.CheckBox,
            IsChecked = current == "asr",
        };
        asrItem.Click += (_, _) => SetWhisperAsrFormat("asr");
        m.Add(asrItem);

        return m;
    }

    private void SetWhisperAsrFormat(string format)
    {
        _config.WhisperAsr.Format = format;
        SaveConfig($"STT protocol set to {format}");
        if (_config.WhisperAsr.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    private async Task SetWhisperAsrApiKeyAsync()
    {
        var value = await InputDialog.ShowAsync("STT service API key / Bearer token",
            "Optional: enter an API key or token if your STT endpoint requires authentication.\n" +
            "Leave blank to disable authentication.", masked: true);
        if (value is null) return;

        _config.WhisperAsr.ApiKey = value.Trim();
        SaveConfig("STT API key updated");
        if (_config.WhisperAsr.Enabled)
            _ = RunWhisperAsrHealthCheckAsync(manual: false);
    }

    // ---- Web search -----------------------------------------------------

    private void ToggleWebSearchEnabled()
    {
        var cfg = _config.WebSearch;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Web search {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetWebSearchChatIdAsync()
    {
        var value = await InputDialog.ShowAsync("Web search Telegram chat ID",
            "The numeric chat ID (or \"@channelusername\") web-search summaries go to — message " +
            "the bot from that chat once, then check its getUpdates response, or ask " +
            "@userinfobot.\nLeave blank to keep the current one.", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        _config.WebSearch.ChatId = value.Trim();
        SaveConfig("Web search chat ID updated");
    }

    // ---- Webhook receipt --------------------------------------------

    private void ToggleWebhookReceiptEnabled()
    {
        var cfg = _config.WebhookReceipt;
        cfg.Enabled = !cfg.Enabled;
        SaveConfig($"Webhook receipt {(cfg.Enabled ? "enabled" : "disabled")}");
    }

    private async Task SetWebhookReceiptChatIdAsync()
    {
        var value = await InputDialog.ShowAsync("Webhook receipt Telegram chat ID",
            "The numeric chat ID (or \"@channelusername\") receipts go to — message the bot from " +
            "that chat once, then check its getUpdates response, or ask @userinfobot.\n" +
            "Leave blank to keep the current one.", masked: false);
        if (value is null || value.Trim().Length == 0) return;

        _config.WebhookReceipt.ChatId = value.Trim();
        SaveConfig("Webhook receipt chat ID updated");
    }

    /// <summary>Sends one real message through the Telegram bot to <paramref name="chatId"/> —
    /// unlike "Test connection" on the bot itself (a bare getMe probe), this confirms the actual
    /// per-feature destination chat is reachable.</summary>
    private async Task SendTelegramTestMessageAsync(string featureName, string chatId)
    {
        var cfg = _config.Telegram;
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.BotToken))
        {
            Notify(featureName, "Telegram isn't enabled, or has no bot token set.", NotifyKind.Error, force: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(chatId))
        {
            Notify(featureName, "No chat ID set.", NotifyKind.Error, force: true);
            return;
        }

        try
        {
            using var telegram = new TelegramClient(cfg);
            await telegram.SendMessageAsync(chatId, $"Index2SP test message — {featureName}", CancellationToken.None);
            Notify(featureName, $"Test message sent to {chatId}.", NotifyKind.Info, force: true);
        }
        catch (Exception ex) when (ex is TelegramApiException or HttpRequestException or TaskCanceledException)
        {
            Notify(featureName, $"Couldn't send: {ex.Message}", NotifyKind.Error, force: true);
        }
    }

    private void SaveConfig(string what)
    {
        try
        {
            _config.Save(_configPath);
            _log.Info($"Config saved: {what}");
        }
        catch (Exception ex)
        {
            _log.Error("Failed to save config", ex);
            Notify("Couldn't save config", ex.Message, NotifyKind.Error);
        }
        finally
        {
            RebuildMenu();
        }
    }

    // ---- run at login ----------------------------------------------

    private static bool SafeStartupEnabled()
    {
        try { return StartupManager.IsEnabled(); }
        catch { return false; }
    }

    private void ToggleCheckForUpdates()
    {
        _config.CheckForUpdates = !_config.CheckForUpdates;
        ConfigureUpdateTimer();
        SaveConfig($"Check for updates automatically {(_config.CheckForUpdates ? "enabled" : "disabled")}");
    }

    private void ToggleStartup()
    {
        try
        {
            var enable = !StartupManager.IsEnabled();
            StartupManager.SetEnabled(enable);
            _log.Info($"Run at login {(enable ? "enabled" : "disabled")}");
            Notify("Start at login", enable
                ? "Index2SP will start when you sign in."
                : "Index2SP will no longer start at login.", NotifyKind.Info);
        }
        catch (Exception ex)
        {
            _log.Error("Failed to change 'Start at login'", ex);
            Notify("Couldn't change 'Start at login'", ex.Message, NotifyKind.Error);
        }
        finally
        {
            RebuildMenu();
        }
    }

    // ---- misc actions --------------------------------------------

    private void CopyWebhookUrl()
    {
        var url = _config.LocalWebhookUrl;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var clipboard = (_logWindow as TopLevel ?? _desktop.MainWindow)?.Clipboard;
                if (clipboard is not null) await clipboard.SetTextAsync(url);
                Notify("Webhook URL", clipboard is not null
                    ? $"{url}  (copied)\nPrepend your HTTPS tunnel host for Pebble."
                    : $"{url}\nPrepend your HTTPS tunnel host for Pebble.", NotifyKind.Info);
            }
            catch (Exception ex)
            {
                _log.Error("Clipboard copy failed", ex);
                Notify("Webhook URL", url, NotifyKind.Info);
            }
        });
    }

    private void OpenConfig()
    {
        try
        {
            if (!File.Exists(_configPath)) _config.Save(_configPath);
        }
        catch (Exception ex)
        {
            _log.Error("Couldn't create config.json", ex);
        }
        OpenPath(_configPath);
    }

    private void OpenPath(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start("open", new[] { path });
            else
                Process.Start("xdg-open", new[] { path });
        }
        catch (Exception ex)
        {
            _log.Error($"Couldn't open {path}", ex);
            Notify("Couldn't open", path, NotifyKind.Error);
        }
    }

    private void ShowLog()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_logWindow is null)
            {
                _logWindow = new LogWindow(_log);
                _logWindow.Closed += (_, _) => _logWindow = null;
            }

            _logWindow.Show();
            _logWindow.Activate();
        });
    }

    private void Quit() => _ = QuitAsync();

    private async Task QuitAsync()
    {
        _healthTimer.Stop();
        _outboxTimer.Stop();
        _updateTimer.Stop();
        await StopServerAsync();
        _tray.IsVisible = false;
        _desktop.Shutdown();
    }

    // ---- webhook-server callbacks (thread-pool threads) ------------

    private void OnTaskCreated(string title, string? taskId) => Dispatcher.UIThread.Post(() =>
    {
        _created++;
        RebuildMenu();
        Notify("Task created", title, NotifyKind.Info);
    });

    private void OnWebhookFailed(string message) => Dispatcher.UIThread.Post(() =>
    {
        _failed++;
        RebuildMenu();
        Notify("Webhook failed", message, NotifyKind.Error);
    });

    private void OnTaskQueued(string title) => Dispatcher.UIThread.Post(() =>
    {
        RebuildMenu();
        Notify("Task queued for retry", $"Super Productivity unreachable — will keep trying.\n{title}",
            NotifyKind.Warning);
    });

    private void OnTestEventReceived(string remote) => Dispatcher.UIThread.Post(() =>
    {
        _tests++;
        RebuildMenu();
        Notify("Test received", $"Pebble webhook is reaching Index2SP (from {remote}). No task created.",
            NotifyKind.Info, force: true);
    });

    // ---- helpers -------------------------------------------------

    private void RefreshTray()
    {
        _tray.Icon = IconRenderer.Tray(_server?.IsRunning == true, _spHealth);
        _tray.ToolTipText = $"Index2SP — {StatusLine()}";
        RebuildMenu();
    }

    private void Notify(string title, string body, NotifyKind kind, bool force = false, string? actionLabel = null, Action? action = null)
    {
        if (!force && kind == NotifyKind.Info && !_config.Notifications) return;
        Notifier.Show(_log, title, body, kind, actionLabel, action);
    }

    public void Dispose()
    {
        _healthTimer.Stop();
        _outboxTimer.Stop();
        _updateTimer.Stop();
        _healthSpClient?.Dispose();
        _classifier.Dispose();
        try { StopServerAsync().GetAwaiter().GetResult(); } catch { /* shutting down */ }
        try { _tray.IsVisible = false; _tray.Dispose(); } catch { /* ignore */ }
        try { _logWindow?.Close(); } catch { /* ignore */ }
    }
}
