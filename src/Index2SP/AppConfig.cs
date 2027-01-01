using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Index2SP;

/// <summary>
/// User configuration, persisted as JSON at %APPDATA%\Index2SP\config.json.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Interface Kestrel binds for the inbound Pebble webhook. Use 127.0.0.1 when a
    /// local tunnel (cloudflared/ngrok) connects to it; use 0.0.0.0 to accept LAN / container traffic.</summary>
    public string ListenAddress { get; set; } = "127.0.0.1";

    /// <summary>TCP port for the inbound webhook listener.</summary>
    public int Port { get; set; } = 8787;

    /// <summary>Path Pebble should POST to, e.g. https://your-tunnel.example/pebble</summary>
    public string WebhookPath { get; set; } = "/pebble";

    /// <summary>
    /// Optional shared secret. When set, the inbound request must carry
    /// "Authorization: Bearer &lt;token&gt;" (configure it as a custom header in the Pebble webhook settings).
    /// A bare token without the "Bearer " prefix is also accepted.
    /// </summary>
    [JsonConverter(typeof(SecretJsonConverter))]
    public string InboundAuthToken { get; set; } = "";

    /// <summary>
    /// Optional HMAC-SHA256 shared secret. When set, inbound requests must carry a valid Pebble Index
    /// webhook v1 signature (X-Index-Signature, X-Index-Timestamp, X-Index-Delivery); a repeat of one already handled is ignored.
    /// If blank, HMAC signature checking is disabled.
    /// </summary>
    [JsonConverter(typeof(SecretJsonConverter))]
    public string HmacSecret { get; set; } = "";

    /// <summary>Super Productivity title cap (the API rejects titles &gt; 300 chars after trim).</summary>
    public int TitleMaxLength { get; set; } = 300;

    /// <summary>When true, show Windows balloon notifications for each success / failure.</summary>
    public bool Notifications { get; set; } = true;

    /// <summary>Seconds between background Super Productivity health checks (GET /health) that keep
    /// the tray status fresh. 0 disables the timer; minimum 15.</summary>
    public int HealthCheckSeconds { get; set; } = 60;

    /// <summary>Consecutive failed probes (across any of the health checks — Super Productivity,
    /// Joplin, Google Calendar, Beeper, Telegram, Wyoming, AI classifier) needed before an outage
    /// notification and outage task fire. A single blip stays quiet. Clamped to 1–20.</summary>
    public int OutageFailureThreshold { get; set; } = 3;

    /// <summary>A webhook whose transcription equals this phrase (trimmed, case-insensitive) is
    /// treated as a connectivity test — it shows a notification instead of creating a task.
    /// This is what Pebble's "send test event" produces. Blank disables the check.</summary>
    public string TestEventPhrase { get; set; } = "Index webhook test event";

    /// <summary>Seconds between retry passes for the disk-backed outbox — tasks that couldn't be
    /// delivered to Super Productivity when their webhook arrived. Clamped to 10–3600.</summary>
    public int OutboxRetrySeconds { get; set; } = 60;

    /// <summary>Give up on a queued task after this many failed delivery attempts and move its file
    /// to outbox\failed\. 0 = retry forever (the default).</summary>
    public int OutboxMaxAttempts { get; set; } = 0;

    /// <summary>When true, periodically check GitHub for a newer release and surface it in the
    /// tray menu. Never downloads or installs anything — just a heads-up with a link.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public SuperProductivityConfig SuperProductivity { get; set; } = new();

    public AiClassifierConfig AiClassifier { get; set; } = new();

    public JoplinConfig Joplin { get; set; } = new();

    public GoogleCalendarConfig GoogleCalendar { get; set; } = new();

    public BeeperConfig Beeper { get; set; } = new();
 
    [JsonPropertyName("whisperAsr")]
    public WhisperAsrConfig WhisperAsr { get; set; } = new();

    /// <summary>Alias for speech-to-text configuration (e.g. Parakeet or Whisper).</summary>
    [JsonPropertyName("stt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WhisperAsrConfig? SttConfigSetting
    {
        get => null;
        set { if (value != null) WhisperAsr = value; }
    }

    /// <summary>Backward-compatibility alias for configurations referencing "whisperLive".</summary>
    [JsonPropertyName("whisperLive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WhisperAsrConfig? LegacyWhisperLive { get; set; }

    /// <summary>Backward-compatibility alias for configurations referencing "wyoming".</summary>
    [JsonPropertyName("wyoming")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WhisperAsrConfig? LegacyWyoming { get; set; }

    /// <summary>Backward-compatibility alias for configurations referencing "whisper".</summary>
    [JsonPropertyName("whisper")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WhisperAsrConfig? LegacyWhisper { get; set; }

    [JsonIgnore]
    public WhisperAsrConfig WhisperLive => WhisperAsr;

    [JsonIgnore]
    public WhisperAsrConfig Wyoming => WhisperAsr;

    [JsonIgnore]
    public WhisperAsrConfig Whisper => WhisperAsr;

    public WebSearchConfig WebSearch { get; set; } = new();

    /// <summary>
    /// Optional: when the AI classifier decides a transcription is a web-search request
    /// ("search the web for...", "google...", "what is the latest version of..."), searches via
    /// whichever provider is selected for classification — Claude and Gemini each have a real
    /// built-in search tool; OpenAI's lives on its separate Responses API. Ollama has no search of
    /// its own, so it falls back to Claude when aiClassifier.apiKey is set, and skips otherwise.
    /// Sends the summary to one Telegram chat. Requires telegram.enabled.
    /// </summary>
    public sealed class WebSearchConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Telegram chat id (or "@channelusername") web-search summaries go to. Its own
        /// setting, independent of webhookReceipt's — the two can go to different chats.</summary>
        public string ChatId { get; set; } = "";

        /// <summary>How many searches Claude may run to answer one query. Clamped 1–10.</summary>
        public int MaxUses { get; set; } = 3;

        /// <summary>Seconds to wait after the search summary is ready before sending it — keeps
        /// it from landing in the same instant as the webhook-receipt message that follows right
        /// after. Clamped 0–60; 0 sends immediately.</summary>
        public int SendDelaySeconds { get; set; } = 5;
    }

    public WebhookReceiptConfig WebhookReceipt { get; set; } = new();

    /// <summary>
    /// Optional: send a short Telegram message for every webhook Index2SP receives, naming what
    /// the AI decided it was ("Webhook Received, Note Created") — a quick receipt independent of
    /// whether the underlying Super Productivity task or destination actually succeeds. Requires
    /// telegram.enabled.
    /// </summary>
    public sealed class WebhookReceiptConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Telegram chat id (or "@channelusername") receipts go to. Its own setting,
        /// independent of webSearch's — the two can go to different chats.</summary>
        public string ChatId { get; set; } = "";
    }

    public TimersConfig Timers { get; set; } = new();

    /// <summary>
    /// Optional: spoken countdown timers ("set a pasta timer for 10 minutes"). Time left is
    /// announced at half, a quarter and done — logged, sent to Telegram (requires telegram.enabled),
    /// and spoken through Home Assistant when homeAssistant.yellEnabled is on.
    /// </summary>
    public sealed class TimersConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Telegram chat id for timer messages. Blank = webhookReceipt.chatId.</summary>
        public string ChatId { get; set; } = "";
    }

    public TimelineConfig Timeline { get; set; } = new();

    /// <summary>
    /// Optional: keep a history of every webhook and what it led to, shown on a page at
    /// /timeline on the webhook listener. Nothing is recorded while disabled, and the page isn't
    /// served until a password is set.
    /// </summary>
    public sealed class TimelineConfig
    {
        public const int MinPasswordLength = 12;

        public bool Enabled { get; set; } = false;

        /// <summary>Password for the page (any user name). At least 12 characters.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string Password { get; set; } = "";

        /// <summary>Days of history to keep. Clamped 1–3650.</summary>
        public int RetentionDays { get; set; } = 90;

        /// <summary>Keep the audio of notes that came with it, so the page can play it. Deleted with its entry.</summary>
        public bool KeepRecordings { get; set; } = true;

        [JsonIgnore]
        public bool IsServed => Enabled && Password is { Length: >= MinPasswordLength };
    }

    public TelegramConfig Telegram { get; set; } = new();

    /// <summary>
    /// Optional: the bot connection used to deliver web-search summaries and webhook receipts —
    /// each of those picks its own destination chat (webSearch.chatId / webhookReceipt.chatId),
    /// so this only holds the bot itself. Create a bot via @BotFather to get a token, then
    /// message the target chat once and use the bot's getUpdates response (or @userinfobot /
    /// @RawDataBot) to find that chat's id.
    /// </summary>
    public sealed class TelegramConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Bot token from @BotFather, e.g. "123456789:AAF...".</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string BotToken { get; set; } = "";

        /// <summary>Seconds to wait for Telegram before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;
    }

    /// <summary>
    /// Optional: when Pebble sends a webhook with an audio file but no transcription text (the
    /// case that's normally rejected with a 422), transcribe the audio locally instead of
    /// dropping it. Connects to a local speech-to-text server running onerahmet/openai-whisper-asr-webservice
    /// over HTTP REST (default: http://127.0.0.1:9000). Never overrides a transcription Pebble
    /// already sent; only fills in for a genuinely audio-only webhook.
    /// </summary>
    public class WhisperAsrConfig
    {
        public bool Enabled { get; set; } = false;

        private string? _mode;

        /// <summary>Operation mode: "embedded" (runs whisper.cpp directly in-process, zero external dependencies)
        /// or "remote" (connects to an external onerahmet/openai-whisper-asr-webservice container).</summary>
        public string Mode
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_mode)) return _mode;
                if (!string.IsNullOrWhiteSpace(BaseUrl) &&
                    !BaseUrl.StartsWith("http://127.0.0.1:9000", StringComparison.OrdinalIgnoreCase) &&
                    !BaseUrl.StartsWith("http://localhost:9000", StringComparison.OrdinalIgnoreCase))
                {
                    return "remote";
                }
                return "embedded";
            }
            set => _mode = value;
        }

        /// <summary>Whisper model name for embedded mode (e.g. "base.en", "tiny.en", "small.en", "base", "small").
        /// Defaults to "base.en".</summary>
        [JsonPropertyName("model")]
        public string Model { get; set; } = "base.en";

        /// <summary>Optional custom path to a local GGML model file (.bin). If specified, overrides the automatic download.</summary>
        public string ModelPath { get; set; } = "";

        /// <summary>Base URL of the external Whisper ASR webservice (default is http://127.0.0.1:9000). Used when Mode is "remote".</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:9000";

        /// <summary>Synonym/alias for BaseUrl.</summary>
        [JsonIgnore]
        public string RemoteUrl
        {
            get => BaseUrl;
            set => BaseUrl = value;
        }

        /// <summary>
        /// Remote API protocol/format: "auto" (default, tries OpenAI /v1/audio/transcriptions then /asr),
        /// "openai" (/v1/audio/transcriptions, standard for Parakeet servers, Speaches, vLLM, OpenAI),
        /// or "asr" (onerahmet/openai-whisper-asr-webservice /asr).
        /// </summary>
        public string Format { get; set; } = "auto";

        /// <summary>
        /// Optional API key or bearer token if the remote ASR service requires authentication.
        /// </summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string ApiKey { get; set; } = "";

        /// <summary>Spoken language code (e.g. "en", "es", "de") to request. Blank uses auto-detection.</summary>
        public string Language { get; set; } = "";

        /// <summary>Seconds to wait for a transcription before giving up and falling back to the
        /// normal audio-only rejection. Clamped 5–120.</summary>
        public int TimeoutSeconds { get; set; } = 30;

        /// <summary>Optional host setting for backward-compatible deserialization from legacy configs.</summary>
        [JsonPropertyName("host")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? HostSetting { get; set; }

        /// <summary>Optional port setting for backward-compatible deserialization from legacy configs.</summary>
        [JsonPropertyName("port")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? PortSetting { get; set; }

        /// <summary>Backward-compatibility helper that gets or sets host in host:port representations.</summary>
        [JsonIgnore]
        public string Host
        {
            get => ParseEndpoint(BaseUrl, 9000).Host;
            set
            {
                var port = ParseEndpoint(BaseUrl, 9000).Port;
                BaseUrl = $"http://{value}:{port}";
            }
        }

        /// <summary>Backward-compatibility helper that gets or sets port in host:port representations.</summary>
        [JsonIgnore]
        public int Port
        {
            get => ParseEndpoint(BaseUrl, 9000).Port;
            set
            {
                var host = ParseEndpoint(BaseUrl, 9000).Host;
                BaseUrl = $"http://{host}:{value}";
            }
        }
    }

    public sealed class WhisperLiveConfig : WhisperAsrConfig { }
    public sealed class WyomingConfig : WhisperAsrConfig { }

    /// <summary>
    /// Optional: when the AI classifier decides a transcription is a request to message someone
    /// ("send a message to Abbie say hello"), send it through Beeper Desktop's local API — which
    /// reaches whatever network (Telegram, WhatsApp, iMessage, etc.) that chat already uses. The
    /// Super Productivity task is still created either way — additive, never a replacement.
    /// Never guesses between ambiguous or missing matches: if the recipient name doesn't match
    /// exactly one existing single-person chat, nothing is sent and it's logged.
    /// </summary>
    public sealed class BeeperConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Beeper Desktop's local API.</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:23373";

        /// <summary>Personal access token created in Beeper Desktop's API/developer settings.
        /// Needs read + write scope (search chats, send messages).</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string ApiToken { get; set; } = "";

        /// <summary>Seconds to wait for Beeper before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;
    }

    public HomeAssistantConfig HomeAssistant { get; set; } = new();

    /// <summary>
    /// Optional: when the AI classifier decides a transcription is a command for a device
    /// ("turn off the kitchen lights"), call Home Assistant's REST API. Limited to lights,
    /// switches, fans, input booleans, covers, scenes and scripts. The Super Productivity task is
    /// still created either way — additive, never a replacement.
    /// </summary>
    public sealed class HomeAssistantConfig
    {
        public bool Enabled { get; set; } = false;

        public string BaseUrl { get; set; } = "http://homeassistant.local:8123";

        /// <summary>Long-lived access token from your HA profile → Security.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string AccessToken { get; set; } = "";

        /// <summary>Seconds to wait before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;

        /// <summary>"Yell dinner is ready" runs <see cref="YellScript"/> to say it out loud instead
        /// of creating a task. Needs <see cref="Enabled"/> too.</summary>
        public bool YellEnabled { get; set; } = false;

        /// <summary>Script that speaks its <c>message</c> variable, e.g. "script.say_greeting".</summary>
        public string YellScript { get; set; } = "";

        /// <summary>Spoken before the yelled words. Blank = just the words.</summary>
        public string YellIntro { get; set; } = "I have been instructed to yell";

        /// <summary>Optional entity that mutes yelling while it is "on", e.g.
        /// "input_boolean.automation_disabler". Blank = never muted.</summary>
        public string YellDisabledBy { get; set; } = "";

        [JsonIgnore]
        public bool CanYell => Enabled && YellEnabled && !string.IsNullOrWhiteSpace(YellScript) && !string.IsNullOrWhiteSpace(AccessToken);
    }

    public SonarrConfig Sonarr { get; set; } = new();

    public RadarrConfig Radarr { get; set; } = new();

    /// <summary>
    /// Optional: when the AI classifier decides a transcription is a request to add a TV show
    /// ("add Severance to Sonarr") or a movie ("get me Dune Part Two"), look it up and add it
    /// through Sonarr / Radarr, monitored and searched for immediately. The Super Productivity
    /// task is still created either way — additive, never a replacement.
    /// </summary>
    public class ArrConfig
    {
        public bool Enabled { get; set; } = false;

        public string BaseUrl { get; set; } = "";

        /// <summary>From Sonarr / Radarr → Settings → General → API Key.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string ApiKey { get; set; } = "";

        /// <summary>Where new titles are stored. Blank = the first root folder configured.</summary>
        public string RootFolderPath { get; set; } = "";

        /// <summary>Quality profile id new titles use. 0 = the first profile configured.</summary>
        public int QualityProfileId { get; set; } = 0;

        /// <summary>Seconds to wait before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;
    }

    public sealed class SonarrConfig : ArrConfig
    {
        public SonarrConfig() => BaseUrl = "http://127.0.0.1:8989";
    }

    public sealed class RadarrConfig : ArrConfig
    {
        public RadarrConfig() => BaseUrl = "http://127.0.0.1:7878";
    }

    /// <summary>
    /// Optional: when the AI classifier decides a transcription describes a dated/timed event
    /// ("dinner with parents on the 18th at 5pm"), also create it on Google Calendar. The Super
    /// Productivity task is still created either way — additive, never a replacement. Needs a
    /// one-time interactive sign-in from the tray (Google Calendar → Connect…) after clientId /
    /// clientSecret are set from a Google Cloud OAuth "Desktop app" client.
    /// </summary>
    public sealed class GoogleCalendarConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>OAuth client id from a Google Cloud "Desktop app" OAuth client
        /// (console.cloud.google.com → APIs &amp; Services → Credentials).</summary>
        public string ClientId { get; set; } = "";

        /// <summary>OAuth client secret from the same credential.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string ClientSecret { get; set; } = "";

        /// <summary>Refresh token from the tray's Connect flow. Blank = not connected.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string RefreshToken { get; set; } = "";

        /// <summary>Calendar to create events on. "primary" = the account's main calendar.</summary>
        public string CalendarId { get; set; } = "primary";

        /// <summary>Seconds to wait for Google before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;
    }

    /// <summary>
    /// Optional: when the AI classifier decides a transcription is a note rather than an
    /// actionable task, also send a copy to Joplin via its Web Clipper API. The Super
    /// Productivity task is still created either way — this is additive, never a replacement.
    /// Requires aiClassifier.enabled, and Joplin running with Tools → Options → Web Clipper →
    /// "Enable Web Clipper Service" turned on.
    /// </summary>
    public sealed class JoplinConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Joplin's Web Clipper API, shown on Tools → Options → Web Clipper.</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:41184";

        /// <summary>Authorisation token from the same Web Clipper settings page.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string AuthToken { get; set; } = "";

        /// <summary>Notebook (folder) id to file notes under. Blank = Joplin's default
        /// (the last notebook selected in the app).</summary>
        public string NotebookId { get; set; } = "";

        /// <summary>Tag ids applied to every note sent to Joplin. Used as-is while
        /// aiClassifier.requireTags is off; used as the fallback when it's on but the AI
        /// didn't come back with a usable Joplin tag.</summary>
        public List<string> DefaultTagIds { get; set; } = new();

        /// <summary>Seconds to wait for Joplin before giving up. Clamped 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;
    }

    /// <summary>
    /// Optional: have Claude read the transcription plus your existing Super Productivity
    /// projects/tags and pick the best fit for each new task, instead of always applying the
    /// static superProductivity.projectId / tagIds. Disabled by default. Any failure (no key,
    /// network, timeout, bad response) falls back to the static config — a task is always
    /// created either way.
    /// </summary>
    public sealed class AiClassifierConfig
    {
        public bool Enabled { get; set; } = false;

        /// <summary>Which backend to use: "claude" (default), "gemini", "openai", or "ollama".
        /// Set from the tray (AI classifier → Provider). Unrecognized values fall back to
        /// "claude". Each provider needs its own credential below before it will actually run.</summary>
        public string Provider { get; set; } = "claude";

        /// <summary>Optional second backend to try when <see cref="Provider"/> fails to classify
        /// (no credential, network, timeout, or a malformed response) — same set of values as
        /// <see cref="Provider"/>, or blank for none. Only tried once the primary has already
        /// failed; if it also fails, the static config is used like any other classify failure.</summary>
        public string FallbackProvider { get; set; } = "";

        /// <summary>Anthropic API key. Get one at https://console.anthropic.com/ .</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string ApiKey { get; set; } = "";

        /// <summary>Claude model id. The default is fast and cheap — plenty for picking a
        /// project/tag from a short list by title match.</summary>
        public string Model { get; set; } = "claude-haiku-4-5";

        /// <summary>Google AI Studio API key. Get one at https://aistudio.google.com/apikey .</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string GeminiApiKey { get; set; } = "";

        /// <summary>Gemini model id.</summary>
        public string GeminiModel { get; set; } = "gemini-2.5-flash";

        /// <summary>OpenAI API key. Get one at https://platform.openai.com/api-keys .</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string OpenAiApiKey { get; set; } = "";

        /// <summary>OpenAI model id.</summary>
        public string OpenAiModel { get; set; } = "gpt-4o-mini";

        /// <summary>Local Ollama server (Tools → no API key needed — it's your own machine).</summary>
        public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434";

        /// <summary>Model name as shown by `ollama list`. Blank disables the Ollama provider even
        /// if selected — there's no sane default, since it depends entirely on what you've pulled
        /// locally, and not every local model supports tool calling. Ollama also can't force a
        /// tool call the way the hosted providers can, so a model that ignores the request just
        /// falls back to the static config, same as any other classify failure.</summary>
        public string OllamaModel { get; set; } = "";

        /// <summary>Seconds to wait for the provider before giving up and using the static
        /// config. Clamped to 2–30.</summary>
        public int TimeoutSeconds { get; set; } = 8;

        /// <summary>When true, the AI must pick at least one Super Productivity tag for every
        /// task (falling back to superProductivity.tagIds only if it still can't), and at least
        /// one Joplin tag for every item it flags as a note (falling back to joplin.defaultTagIds
        /// only if it still can't). When false, the AI isn't asked to pick tags at all — every
        /// task/note just gets the configured default tags.</summary>
        public bool RequireTags { get; set; } = false;

        /// <summary>When true (and only takes effect while <see cref="RequireTags"/> is also on),
        /// the configured superProductivity.tagIds default tags are added alongside whatever tags
        /// the AI picked, instead of the AI's picks replacing them. Off by default.</summary>
        public bool AlwaysAddDefaultTag { get; set; } = false;

        /// <summary>When true, a transcription routed to Joplin, Google Calendar, or Beeper (as
        /// a note, calendar event, or message) skips the Super Productivity task as long as that
        /// destination actually succeeds — avoiding a duplicate. If the destination attempt fails
        /// (or its integration isn't enabled), the Super Productivity task is still created as a
        /// fallback. Plain tasks and shopping-list items are unaffected — there's no other
        /// destination for those. Off by default (current behaviour: always additive).</summary>
        public bool ExclusiveRouting { get; set; } = false;
    }

    public sealed class SuperProductivityConfig
    {
        /// <summary>Base URL of the Super Productivity desktop Local REST API.</summary>
        public string BaseUrl { get; set; } = "http://127.0.0.1:3876";

        /// <summary>Access token from Super Productivity: Settings → Misc → Local REST API.
        /// Sent as "Authorization: Bearer &lt;token&gt;". Leave blank if your build does not require it.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string AccessToken { get; set; } = "";

        /// <summary>Optional project to file every created task under (must be an existing active project id).
        /// Blank => Super Productivity's default inbox.</summary>
        public string ProjectId { get; set; } = "";

        /// <summary>Optional tag ids applied to every created task.</summary>
        public List<string> TagIds { get; set; } = new();

        /// <summary>Optional time estimate (Super Productivity's "duration") applied to every
        /// created task, in minutes. 0 = don't set one. Clamped 0–1440 (24h).</summary>
        public int TaskDurationMinutes { get; set; } = 0;

        /// <summary>Priority applied to every created task unless the AI classifier picks one:
        /// 1 = Low, 2 = Medium, 3 = High. 0 = don't set one. Clamped 0–3.</summary>
        public int DefaultPriority { get; set; } = 0;

        /// <summary>Optional: when the AI classifier (aiClassifier.enabled) detects a shopping /
        /// errands item, file it under this project instead of whatever project it would
        /// otherwise have picked. Blank = no override, the classifier's normal pick stands.
        /// Ignored while the classifier is disabled.</summary>
        public string ShoppingProjectId { get; set; } = "";

        /// <summary>Optional: one tag applied to every task created from a Pebble capture
        /// (e.g. a "voice-note" / "index" tag you can filter on in Super Productivity).
        /// Give the tag id directly here…</summary>
        public string CaptureTagId { get; set; } = "";

        /// <summary>…or give the tag's name here and Index2SP resolves it to an id via GET /tags
        /// (the tag must already exist in Super Productivity — the REST API cannot create tags).
        /// Ignored when CaptureTagId is set.</summary>
        public string CaptureTagName { get; set; } = "";

        /// <summary>Optional fallback: when the Local REST API can't be reached (Super Productivity
        /// not running), create the task by uploading it straight to a SuperSync server instead.</summary>
        public SuperSyncConfig SuperSync { get; set; } = new();
    }

    public sealed class SuperSyncConfig
    {
        /// <summary>Use SuperSync when the Local REST API is unreachable. Off by default.</summary>
        public bool Enabled { get; set; } = false;

        /// <summary>SuperSync server URL — the hosted one, or your self-hosted server.</summary>
        public string BaseUrl { get; set; } = "https://sync.super-productivity.com";

        /// <summary>Access token from the SuperSync server's web page after logging in (the same one
        /// Super Productivity's Settings → Sync → SuperSync uses).</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string AccessToken { get; set; } = "";

        /// <summary>Your SuperSync encryption password, exactly as set in Super Productivity. Every
        /// op is end-to-end encrypted with it; a wrong one produces tasks SP can't read.</summary>
        [JsonConverter(typeof(SecretJsonConverter))]
        public string EncryptionPassword { get; set; } = "";
    }

    // ---- persistence -------------------------------------------------------

    [JsonIgnore]
    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Index2SP");

    [JsonIgnore]
    public static string DefaultPath => Path.Combine(ConfigDirectory, "config.json");

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppConfig LoadOrCreate(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (!File.Exists(path))
        {
            var fresh = new AppConfig();
            fresh.Save(path);
            return fresh;
        }

        var json = File.ReadAllText(path);
        SecretProtector.ResetFailures();
        var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                  ?? throw new InvalidDataException("config.json deserialized to null");
        cfg.UndecryptableSecrets = SecretProtector.Failures;
        cfg.Normalize();
        // Also encrypts any secret still in plain text on disk (typed in by hand, or from a
        // version before encryption existed).
        PopulateMissingDefaults(path, cfg);
        return cfg;
    }

    /// <summary>How many encrypted secrets in config.json couldn't be decrypted on load (secret.key
    /// missing or replaced). They're kept as-is on disk; the affected integrations won't
    /// authenticate until secret.key is restored or the values are re-entered.</summary>
    [JsonIgnore]
    public int UndecryptableSecrets { get; private set; }

    /// <summary>
    /// Inspects the configuration file on disk, merges any schema defaults that are not already
    /// populated, prunes obsolete legacy aliases that were migrated, and saves the updated
    /// configuration file if modified.
    /// Returns true if the file was modified and updated on disk, false otherwise.
    /// </summary>
    public static bool PopulateMissingDefaults(string path, AppConfig? loadedConfig = null)
    {
        if (!File.Exists(path)) return false;

        string originalJson;
        try
        {
            originalJson = File.ReadAllText(path);
        }
        catch
        {
            return false;
        }

        JsonObject? targetObj;
        try
        {
            var docOptions = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            };
            var node = JsonNode.Parse(originalJson, documentOptions: docOptions);
            targetObj = node as JsonObject;
        }
        catch
        {
            return false;
        }

        if (targetObj is null) return false;

        AppConfig sourceConfig;
        if (loadedConfig is not null)
        {
            sourceConfig = loadedConfig;
        }
        else
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<AppConfig>(originalJson, JsonOptions) ?? new AppConfig();
                parsed.Normalize();
                sourceConfig = parsed;
            }
            catch
            {
                sourceConfig = new AppConfig();
                sourceConfig.Normalize();
            }
        }

        var schemaNode = JsonSerializer.SerializeToNode(sourceConfig, JsonOptions) as JsonObject;
        if (schemaNode is null) return false;

        bool modified = false;
        var mergedObj = MergeObjects(targetObj, schemaNode, parentKey: null, ref modified);

        if (modified)
        {
            try
            {
                var tmp = path + ".tmp";
                var formatted = JsonSerializer.Serialize(mergedObj, JsonOptions);
                File.WriteAllText(tmp, formatted);
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static JsonObject MergeObjects(JsonObject target, JsonObject schema, string? parentKey, ref bool modified)
    {
        var result = new JsonObject();

        // 1. Iterate through schema properties in canonical declaration order
        foreach (var (schemaKey, schemaVal) in schema)
        {
            // Find case-insensitive match in target
            string? targetKey = null;
            JsonNode? targetVal = null;
            foreach (var (k, v) in target)
            {
                if (string.Equals(k, schemaKey, StringComparison.OrdinalIgnoreCase))
                {
                    targetKey = k;
                    targetVal = v;
                    break;
                }
            }

            if (targetKey is null)
            {
                // Property missing in target -> populate from schema
                result[schemaKey] = schemaVal?.DeepClone();
                modified = true;
            }
            else
            {
                // Check if key casing differed from canonical camelCase
                if (!string.Equals(targetKey, schemaKey, StringComparison.Ordinal))
                {
                    modified = true;
                }

                if (schemaVal is JsonObject schemaChild)
                {
                    if (targetVal is JsonObject targetChild)
                    {
                        result[schemaKey] = MergeObjects(targetChild, schemaChild, parentKey: schemaKey, ref modified);
                    }
                    else
                    {
                        // Target has null or non-object where object was expected
                        result[schemaKey] = schemaChild.DeepClone();
                        modified = true;
                    }
                }
                else
                {
                    // Primitive or array property
                    if (targetVal is null && schemaVal is not null)
                    {
                        result[schemaKey] = schemaVal.DeepClone();
                        modified = true;
                    }
                    else if (IsPlaintextSecret(targetVal, schemaVal))
                    {
                        // A secret still in plain text on disk — replace it with its encrypted form.
                        result[schemaKey] = schemaVal!.DeepClone();
                        modified = true;
                    }
                    else
                    {
                        result[schemaKey] = targetVal?.DeepClone();
                    }
                }
            }
        }

        // 2. Preserve any extra properties from target that are not in schema,
        // unless they are obsolete legacy aliases that were already migrated.
        foreach (var (targetKey, targetVal) in target)
        {
            bool inSchema = false;
            foreach (var (sk, _) in schema)
            {
                if (string.Equals(sk, targetKey, StringComparison.OrdinalIgnoreCase))
                {
                    inSchema = true;
                    break;
                }
            }

            if (!inSchema)
            {
                if (IsObsoleteAlias(targetKey, parentKey))
                {
                    // Obsolete alias was already migrated and is now pruned from disk
                    modified = true;
                }
                else
                {
                    result[targetKey] = targetVal?.DeepClone();
                }
            }
        }

        return result;
    }

    private static bool IsPlaintextSecret(JsonNode? targetVal, JsonNode? schemaVal) =>
        schemaVal is JsonValue sv && sv.TryGetValue<string>(out var encrypted) && SecretProtector.IsProtected(encrypted)
        && targetVal is JsonValue tv && tv.TryGetValue<string>(out var onDisk) && !SecretProtector.IsProtected(onDisk);

    private static bool IsObsoleteAlias(string key, string? parentKey)
    {
        if (parentKey is null)
        {
            return key.Equals("whisperLive", StringComparison.OrdinalIgnoreCase)
                || key.Equals("wyoming", StringComparison.OrdinalIgnoreCase)
                || key.Equals("whisper", StringComparison.OrdinalIgnoreCase)
                || key.Equals("stt", StringComparison.OrdinalIgnoreCase)
                || key.Equals("audioOnlyFallback", StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(parentKey, "whisperAsr", StringComparison.OrdinalIgnoreCase))
        {
            return key.Equals("host", StringComparison.OrdinalIgnoreCase)
                || key.Equals("port", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }

    private void Normalize()
    {
        InboundAuthToken = InboundAuthToken?.Trim() ?? "";
        HmacSecret = HmacSecret?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(ListenAddress)) ListenAddress = "127.0.0.1";
        if (Port is <= 0 or > 65535) Port = 8787;
        if (string.IsNullOrWhiteSpace(WebhookPath)) WebhookPath = "/pebble";
        if (!WebhookPath.StartsWith('/')) WebhookPath = "/" + WebhookPath;
        WebhookPath = WebhookPath.TrimEnd('/');
        if (WebhookPath.Length == 0) WebhookPath = "/pebble";
        if (TitleMaxLength is < 10 or > 300) TitleMaxLength = 300;
        if (HealthCheckSeconds != 0)
            HealthCheckSeconds = Math.Clamp(HealthCheckSeconds, 15, 3600);
        OutageFailureThreshold = Math.Clamp(OutageFailureThreshold, 1, 20);
        OutboxRetrySeconds = Math.Clamp(OutboxRetrySeconds, 10, 3600);
        if (OutboxMaxAttempts < 0) OutboxMaxAttempts = 0;
        AiClassifier ??= new AiClassifierConfig();
        AiClassifier.TimeoutSeconds = Math.Clamp(AiClassifier.TimeoutSeconds, 2, 30);
        AiClassifier.Provider = AiClassifier.Provider?.Trim().ToLowerInvariant() switch
        {
            "gemini" => "gemini",
            "openai" => "openai",
            "ollama" => "ollama",
            _ => "claude",
        };
        AiClassifier.FallbackProvider = AiClassifier.FallbackProvider?.Trim().ToLowerInvariant() switch
        {
            "claude" => "claude",
            "gemini" => "gemini",
            "openai" => "openai",
            "ollama" => "ollama",
            _ => "",
        };
        if (string.IsNullOrWhiteSpace(AiClassifier.GeminiModel)) AiClassifier.GeminiModel = "gemini-2.5-flash";
        if (string.IsNullOrWhiteSpace(AiClassifier.OpenAiModel)) AiClassifier.OpenAiModel = "gpt-4o-mini";
        if (string.IsNullOrWhiteSpace(AiClassifier.OllamaBaseUrl)) AiClassifier.OllamaBaseUrl = "http://127.0.0.1:11434";
        AiClassifier.OllamaBaseUrl = AiClassifier.OllamaBaseUrl.TrimEnd('/');
        Joplin ??= new JoplinConfig();
        Joplin.TimeoutSeconds = Math.Clamp(Joplin.TimeoutSeconds, 2, 30);
        if (string.IsNullOrWhiteSpace(Joplin.BaseUrl)) Joplin.BaseUrl = "http://127.0.0.1:41184";
        Joplin.BaseUrl = Joplin.BaseUrl.TrimEnd('/');
        Joplin.DefaultTagIds ??= new List<string>();
        GoogleCalendar ??= new GoogleCalendarConfig();
        GoogleCalendar.TimeoutSeconds = Math.Clamp(GoogleCalendar.TimeoutSeconds, 2, 30);
        if (string.IsNullOrWhiteSpace(GoogleCalendar.CalendarId)) GoogleCalendar.CalendarId = "primary";
        Beeper ??= new BeeperConfig();
        Beeper.TimeoutSeconds = Math.Clamp(Beeper.TimeoutSeconds, 2, 30);
        if (string.IsNullOrWhiteSpace(Beeper.BaseUrl)) Beeper.BaseUrl = "http://127.0.0.1:23373";
        HomeAssistant ??= new HomeAssistantConfig();
        HomeAssistant.TimeoutSeconds = Math.Clamp(HomeAssistant.TimeoutSeconds, 2, 30);
        if (string.IsNullOrWhiteSpace(HomeAssistant.BaseUrl)) HomeAssistant.BaseUrl = "http://homeassistant.local:8123";
        HomeAssistant.BaseUrl = HomeAssistant.BaseUrl.TrimEnd('/');
        HomeAssistant.YellScript = (HomeAssistant.YellScript ?? "").Trim();
        HomeAssistant.YellIntro = (HomeAssistant.YellIntro ?? "").Trim();
        HomeAssistant.YellDisabledBy = (HomeAssistant.YellDisabledBy ?? "").Trim();
        Sonarr ??= new SonarrConfig();
        Radarr ??= new RadarrConfig();
        foreach (var arr in new ArrConfig[] { Sonarr, Radarr })
        {
            arr.TimeoutSeconds = Math.Clamp(arr.TimeoutSeconds, 2, 30);
            arr.BaseUrl = arr.BaseUrl.TrimEnd('/');
        }
        if (LegacyWhisperLive is not null)
        {
            if (LegacyWhisperLive.Enabled) WhisperAsr.Enabled = true;
            if (!string.IsNullOrWhiteSpace(LegacyWhisperLive.HostSetting))
            {
                var port = LegacyWhisperLive.PortSetting ?? 9000;
                WhisperAsr.BaseUrl = $"http://{LegacyWhisperLive.HostSetting}:{port}";
            }
            else if (!string.IsNullOrWhiteSpace(LegacyWhisperLive.BaseUrl) && LegacyWhisperLive.BaseUrl != "http://127.0.0.1:9000")
            {
                WhisperAsr.BaseUrl = LegacyWhisperLive.BaseUrl;
            }
            if (!string.IsNullOrWhiteSpace(LegacyWhisperLive.Language))
                WhisperAsr.Language = LegacyWhisperLive.Language;
            if (LegacyWhisperLive.TimeoutSeconds != 30 && LegacyWhisperLive.TimeoutSeconds != 0)
                WhisperAsr.TimeoutSeconds = LegacyWhisperLive.TimeoutSeconds;
        }

        if (LegacyWyoming is not null)
        {
            if (LegacyWyoming.Enabled) WhisperAsr.Enabled = true;
            if (!string.IsNullOrWhiteSpace(LegacyWyoming.HostSetting))
            {
                var port = LegacyWyoming.PortSetting ?? 10300;
                WhisperAsr.BaseUrl = $"http://{LegacyWyoming.HostSetting}:{port}";
            }
            else if (!string.IsNullOrWhiteSpace(LegacyWyoming.BaseUrl) && LegacyWyoming.BaseUrl != "http://127.0.0.1:9000")
            {
                WhisperAsr.BaseUrl = LegacyWyoming.BaseUrl;
            }
            if (!string.IsNullOrWhiteSpace(LegacyWyoming.Language))
                WhisperAsr.Language = LegacyWyoming.Language;
            if (LegacyWyoming.TimeoutSeconds != 30 && LegacyWyoming.TimeoutSeconds != 0)
                WhisperAsr.TimeoutSeconds = LegacyWyoming.TimeoutSeconds;
        }

        if (LegacyWhisper is not null)
        {
            if (LegacyWhisper.Enabled) WhisperAsr.Enabled = true;
            if (!string.IsNullOrWhiteSpace(LegacyWhisper.HostSetting))
            {
                var port = LegacyWhisper.PortSetting ?? 9000;
                WhisperAsr.BaseUrl = $"http://{LegacyWhisper.HostSetting}:{port}";
            }
            else if (!string.IsNullOrWhiteSpace(LegacyWhisper.BaseUrl) && LegacyWhisper.BaseUrl != "http://127.0.0.1:9000")
            {
                WhisperAsr.BaseUrl = LegacyWhisper.BaseUrl;
            }
            if (!string.IsNullOrWhiteSpace(LegacyWhisper.Language))
                WhisperAsr.Language = LegacyWhisper.Language;
            if (LegacyWhisper.TimeoutSeconds != 30 && LegacyWhisper.TimeoutSeconds != 0)
                WhisperAsr.TimeoutSeconds = LegacyWhisper.TimeoutSeconds;
        }

        WhisperAsr ??= new WhisperAsrConfig();
        if (!string.IsNullOrWhiteSpace(WhisperAsr.HostSetting))
        {
            var p = WhisperAsr.PortSetting ?? ParseEndpoint(WhisperAsr.BaseUrl, 9000).Port;
            WhisperAsr.BaseUrl = $"http://{WhisperAsr.HostSetting}:{p}";
        }
        WhisperAsr.HostSetting = null;
        WhisperAsr.PortSetting = null;
        LegacyWhisperLive = null;
        LegacyWyoming = null;
        LegacyWhisper = null;
        WhisperAsr.TimeoutSeconds = Math.Clamp(WhisperAsr.TimeoutSeconds, 5, 120);
        if (string.IsNullOrWhiteSpace(WhisperAsr.BaseUrl))
        {
            WhisperAsr.BaseUrl = "http://127.0.0.1:9000";
        }
        else
        {
            var trimmedUrl = WhisperAsr.BaseUrl.Trim();
            if (!trimmedUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !trimmedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var (h, p) = ParseEndpoint(trimmedUrl, 9000);
                WhisperAsr.BaseUrl = $"http://{h}:{p}";
            }
            WhisperAsr.BaseUrl = WhisperAsr.BaseUrl.TrimEnd('/');
        }
        WhisperAsr.Format = WhisperAsr.Format?.Trim().ToLowerInvariant() switch
        {
            "openai" or "parakeet" => "openai",
            "asr" or "webservice" => "asr",
            _ => "auto"
        };
        WhisperAsr.ApiKey = WhisperAsr.ApiKey?.Trim() ?? "";
        WebSearch ??= new WebSearchConfig();
        WebSearch.MaxUses = Math.Clamp(WebSearch.MaxUses, 1, 10);
        WebSearch.SendDelaySeconds = Math.Clamp(WebSearch.SendDelaySeconds, 0, 60);
        WebhookReceipt ??= new WebhookReceiptConfig();
        Timers ??= new TimersConfig();
        Timeline ??= new TimelineConfig();
        Timeline.Password = Timeline.Password?.Trim() ?? "";
        Timeline.RetentionDays = Math.Clamp(Timeline.RetentionDays, 1, 3650);
        Telegram ??= new TelegramConfig();
        Telegram.TimeoutSeconds = Math.Clamp(Telegram.TimeoutSeconds, 2, 30);
        SuperProductivity ??= new SuperProductivityConfig();
        if (string.IsNullOrWhiteSpace(SuperProductivity.BaseUrl))
            SuperProductivity.BaseUrl = "http://127.0.0.1:3876";
        SuperProductivity.BaseUrl = SuperProductivity.BaseUrl.TrimEnd('/');
        SuperProductivity.TagIds ??= new List<string>();
        SuperProductivity.TaskDurationMinutes = Math.Clamp(SuperProductivity.TaskDurationMinutes, 0, 1440);
        SuperProductivity.DefaultPriority = Math.Clamp(SuperProductivity.DefaultPriority, 0, 3);
        SuperProductivity.SuperSync ??= new SuperSyncConfig();
        if (string.IsNullOrWhiteSpace(SuperProductivity.SuperSync.BaseUrl))
            SuperProductivity.SuperSync.BaseUrl = "https://sync.super-productivity.com";
        SuperProductivity.SuperSync.BaseUrl = SuperProductivity.SuperSync.BaseUrl.Trim().TrimEnd('/');
        SuperProductivity.SuperSync.AccessToken = SuperProductivity.SuperSync.AccessToken?.Trim() ?? "";
        SuperProductivity.SuperSync.EncryptionPassword ??= "";
    }

    public static (string Host, int Port) ParseEndpoint(string? endpoint, int defaultPort = 9000)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return ("127.0.0.1", defaultPort);

        var trimmed = endpoint.Trim();
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[5..];
        else if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[6..];
        else if (trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[6..];
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..];
        else if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[8..];

        trimmed = trimmed.TrimEnd('/');
        var colon = trimmed.LastIndexOf(':');
        if (colon > 0 && int.TryParse(trimmed[(colon + 1)..], out var port) && port is > 0 and <= 65535)
        {
            var host = trimmed[..colon].Trim('[', ']');
            return (string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host, port);
        }

        return (trimmed.Trim('[', ']'), defaultPort);
    }

    /// <summary>Best-effort local URL to show the user (they still put the tunnel host in front).</summary>
    [JsonIgnore]
    public string LocalWebhookUrl => $"http://{ListenAddress}:{Port}{WebhookPath}";
}
