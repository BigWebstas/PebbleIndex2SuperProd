using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;

namespace Index2SP;

/// <summary>
/// Asks an AI backend (Claude, Gemini, OpenAI, or a local Ollama model — <see
/// cref="AppConfig.AiClassifierConfig.Provider"/>) to pick the Super Productivity project and
/// tags for a transcription, from the project/tag lists the caller already pulled from the SP
/// API. Never throws — any failure (disabled, no key, network, timeout, malformed response, an
/// id that isn't in the lists passed in) returns null, and the caller keeps whatever
/// PayloadConverter already set from the static config.
/// </summary>
public sealed class AiTaskClassifier : IDisposable
{
    private readonly AppConfig.AiClassifierConfig _config;
    private readonly Logger _log;
    private HttpClient? _http;

    public AiTaskClassifier(AppConfig.AiClassifierConfig config, Logger log)
    {
        _config = config;
        _log = log;
    }

    /// <summary>Shared across every raw-REST call below (Gemini, OpenAI, Ollama) instead of
    /// opening a fresh connection — and for Gemini/OpenAI a fresh TLS handshake — per call.</summary>
    private HttpClient Http => _http ??= new HttpClient();

    public void Dispose() => _http?.Dispose();

    public sealed record Classification(
        string? ProjectId, List<string> TagIds, string? TaskTitle, bool IsNote, bool IsShopping, List<string> ShoppingItems,
        List<string> JoplinTagIds, bool IsCalendarEvent, string? EventTitle, DateTimeOffset? EventStart, DateTimeOffset? EventEnd,
        bool EventAllDay, bool IsMessage, string? MessageRecipient, string? MessageText, string? MessagePlatform,
        bool IsWebSearch, string? WebSearchQuery, string? ShoppingMerchant, int? Priority, string? MediaKind = null,
        string? MediaTitle = null, string? HomeAction = null, List<string>? HomeEntityIds = null, bool IsQuestion = false, string? QuestionText = null,
        string? HomeAnswer = null, string? SortedBy = null);

    /// <param name="joplinTags">Existing Joplin tags, only consulted (and only asked of the AI)
    /// while <see cref="AppConfig.AiClassifierConfig.RequireTags"/> is on. Pass an empty list
    /// when Joplin isn't enabled.</param>
    /// <param name="referenceTime">When the transcription was recorded, in local time — used so
    /// the AI can resolve relative dates like "the 18th" or "next Tuesday" for both the Super
    /// Productivity due date and (when enabled) the Google Calendar event.</param>
    /// <param name="includeMessage">Whether to ask the AI to detect a "send a message to X" intent
    /// at all — pass the caller's Beeper enabled flag.</param>
    /// <param name="includeWebSearch">Whether to ask the AI to detect a "search the web for X"
    /// intent at all — pass the caller's web search + Beeper enabled flag.</param>
    /// <param name="includeQuestion">Whether to ask the AI to detect a question to be answered
    /// right now — pass whether an answer can actually be delivered (receipt chat + search credential).</param>
    /// <param name="homeEntities">Home Assistant entities with their current state; when non-empty the AI is
    /// also asked to detect a device command and pick from these. Pass an empty list when Home
    /// Assistant isn't enabled.</param>
    /// <param name="includeMedia">Whether to ask the AI to detect an "add this TV show / movie"
    /// intent at all — pass the caller's Sonarr / Radarr enabled flag.</param>
    public async Task<Classification?> ClassifyAsync(
        string transcription,
        IReadOnlyList<SpNamedItem> projects,
        IReadOnlyList<SpNamedItem> tags,
        IReadOnlyList<SpNamedItem> joplinTags,
        DateTimeOffset referenceTime,
        bool includeMessage,
        bool includeWebSearch,
        bool includeMedia,
        IReadOnlyList<HomeAssistantClient.Entity> homeEntities,
        bool includeQuestion,
        CancellationToken ct)
    {
        if (!_config.Enabled) return null;
        if (projects.Count == 0 && tags.Count == 0) return null;

        var requireTags = _config.RequireTags;
        var fields = BuildFieldSpecs(requireTags, includeMessage, includeWebSearch, includeMedia, homeEntities.Count > 0, includeQuestion);
        var prompt = BuildPrompt(transcription, projects, tags, joplinTags, requireTags, referenceTime, includeMessage, includeWebSearch, includeMedia, homeEntities, includeQuestion);

        var primary = _config.Provider;
        var used = primary;
        var args = await TryClassifyWithProviderAsync(primary, prompt, fields, ct);

        if (args is null)
        {
            var fallback = _config.FallbackProvider;
            if (!string.IsNullOrWhiteSpace(fallback) && fallback != primary)
            {
                _log.Warn($"AI classify ({primary}) failed — trying fallback provider {fallback}");
                used = fallback;
                args = await TryClassifyWithProviderAsync(fallback, prompt, fields, ct);
            }
        }

        if (args is null)
        {
            _log.Warn("AI classify: no provider produced a usable result, using static config instead");
            return null;
        }

        return BuildClassification(args, projects, tags, joplinTags, requireTags, includeMessage, includeWebSearch, includeMedia, homeEntities, includeQuestion)
            with { SortedBy = DisplayName(used) };
    }

    private string DisplayName(string provider) => provider switch
    {
        "gemini" => $"Gemini ({_config.GeminiModel})",
        "openai" => $"OpenAI ({_config.OpenAiModel})",
        "ollama" => $"Ollama ({_config.OllamaModel})",
        _ => $"Claude ({_config.Model})",
    };

    /// <summary>One provider attempt: null on any failure (no credential, network, timeout,
    /// malformed response, or a response with no usable tool call) — never throws, so the caller
    /// can try a fallback provider or give up.</summary>
    private async Task<IReadOnlyDictionary<string, JsonElement>?> TryClassifyWithProviderAsync(
        string provider, string prompt, List<FieldSpec> fields, CancellationToken ct)
    {
        if (!HasCredential(provider)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_config.TimeoutSeconds));

        try
        {
            var args = provider switch
            {
                "gemini" => await ClassifyWithGeminiAsync(prompt, fields, cts.Token),
                "openai" => await ClassifyWithOpenAiAsync(prompt, fields, cts.Token),
                "ollama" => await ClassifyWithOllamaAsync(prompt, fields, cts.Token),
                _ => await ClassifyWithClaudeAsync(prompt, fields, cts.Token),
            };

            if (args is null)
                _log.Warn($"AI classify ({provider}): response had no usable tool call");

            return args;
        }
        catch (Exception ex) when (ex is AnthropicException or HttpRequestException or OperationCanceledException or JsonException)
        {
            _log.Warn($"AI classify ({provider}) failed: {ex.Message}");
            return null;
        }
    }

    private bool HasCredential(string provider) => provider switch
    {
        "gemini" => !string.IsNullOrWhiteSpace(_config.GeminiApiKey),
        "openai" => !string.IsNullOrWhiteSpace(_config.OpenAiApiKey),
        "ollama" => !string.IsNullOrWhiteSpace(_config.OllamaModel),
        _ => !string.IsNullOrWhiteSpace(_config.ApiKey),
    };

    /// <summary>Probes whichever provider is currently selected — used by the tray's health
    /// check and "Test all connections". Throws with a human-readable message on any failure
    /// (not configured, network, auth, model not found/pulled); never returns a failure as a
    /// plain value, matching the other integration clients' TestAsync methods.</summary>
    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        if (!_config.Enabled)
            throw new InvalidOperationException("AI classifier is disabled.");

        var provider = _config.Provider;
        if (!HasCredential(provider))
            throw new InvalidOperationException($"No credential set for {provider}.");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(_config.TimeoutSeconds));

        return provider switch
        {
            "gemini" => await TestGeminiAsync(cts.Token),
            "openai" => await TestOpenAiAsync(cts.Token),
            "ollama" => await TestOllamaAsync(cts.Token),
            _ => await TestClaudeAsync(cts.Token),
        };
    }

    private async Task<string> TestClaudeAsync(CancellationToken ct)
    {
        using var client = new AnthropicClient { ApiKey = _config.ApiKey };
        var model = await client.Models.Retrieve(_config.Model, cancellationToken: ct);
        return $"OK — Claude reachable, model \"{model.ID}\" available";
    }

    private async Task<string> TestGeminiAsync(CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(_config.GeminiModel) ? "gemini-2.5-flash" : _config.GeminiModel.Trim();
        var http = Http;
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}");
        req.Headers.Add("x-goog-api-key", _config.GeminiApiKey);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Gemini returned HTTP {(int)resp.StatusCode} for model \"{model}\".");

        return $"OK — Gemini reachable, model \"{model}\" available";
    }

    private async Task<string> TestOpenAiAsync(CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(_config.OpenAiModel) ? "gpt-4o-mini" : _config.OpenAiModel.Trim();
        var http = Http;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.openai.com/v1/models/{Uri.EscapeDataString(model)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"OpenAI returned HTTP {(int)resp.StatusCode} for model \"{model}\".");

        return $"OK — OpenAI reachable, model \"{model}\" available";
    }

    private async Task<string> TestOllamaAsync(CancellationToken ct)
    {
        using var ollama = new OllamaClient(_config.OllamaBaseUrl, _config.TimeoutSeconds);
        var models = await ollama.GetModelsAsync(ct);
        if (!models.Any(m => m.Id == _config.OllamaModel))
            throw new Exception($"Reached Ollama but model \"{_config.OllamaModel}\" isn't in the pulled list " +
                                 $"({models.Count} model(s) pulled).");

        return $"OK — Ollama reachable, model \"{_config.OllamaModel}\" is pulled";
    }

    /// <summary>Real Claude models available to this API key, newest first — used to build the
    /// tray's model picker instead of the hardcoded fallback list.</summary>
    public async Task<IReadOnlyList<SpNamedItem>> ListClaudeModelsAsync(CancellationToken ct = default)
    {
        using var client = new AnthropicClient { ApiKey = _config.ApiKey };
        var page = await client.Models.List(new Anthropic.Models.Models.ModelListParams { Limit = 100 }, cancellationToken: ct);
        return page.Items
            .OrderByDescending(m => m.CreatedAt)
            .Select(m => new SpNamedItem(m.ID, m.DisplayName))
            .ToList();
    }

    /// <summary>Real Gemini models available to this API key that support generateContent (the
    /// call classification uses) — used to build the tray's model picker instead of the
    /// hardcoded fallback list. Gemini's list endpoint doesn't expose a creation date, so this
    /// keeps the API's own ordering.</summary>
    public async Task<IReadOnlyList<SpNamedItem>> ListGeminiModelsAsync(CancellationToken ct = default)
    {
        var list = new List<SpNamedItem>();
        string? pageToken = null;
        var pages = 0;
        do
        {
            var url = "https://generativelanguage.googleapis.com/v1beta/models?pageSize=100" +
                      (pageToken is null ? "" : $"&pageToken={Uri.EscapeDataString(pageToken)}");
            var http = Http;
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("x-goog-api-key", _config.GeminiApiKey);
            using var resp = await http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new Exception($"Gemini returned HTTP {(int)resp.StatusCode} listing models: {Truncate(text)}");

            var root = JsonSerializer.Deserialize<JsonElement>(text);
            if (root.TryGetProperty("models", out var models) && models.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in models.EnumerateArray())
                {
                    var supportsGenerate = m.TryGetProperty("supportedGenerationMethods", out var methods) &&
                        methods.ValueKind == JsonValueKind.Array &&
                        methods.EnumerateArray().Any(x => x.GetString() == "generateContent");
                    if (!supportsGenerate) continue;

                    var name = m.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                    if (name is not { Length: > 0 }) continue;
                    var id = name.StartsWith("models/") ? name["models/".Length..] : name;

                    var displayName = m.TryGetProperty("displayName", out var dEl) ? dEl.GetString() : null;
                    list.Add(new SpNamedItem(id, string.IsNullOrWhiteSpace(displayName) ? id : displayName));
                }
            }

            pageToken = root.TryGetProperty("nextPageToken", out var npt) ? npt.GetString() : null;
            pages++;
        } while (!string.IsNullOrWhiteSpace(pageToken) && pages < 5);

        return list;
    }

    /// <summary>
    /// Runs a real web search and returns a text summary (null on any failure, or if a provider
    /// produced nothing usable). Uses whichever provider is currently selected for classification
    /// — Claude and Gemini both have a real built-in search tool; OpenAI's lives on its separate
    /// Responses API (not the Chat Completions endpoint classification uses). Ollama has no web
    /// access of its own, so it falls back to Claude when a key is set for it, and skips search
    /// entirely otherwise — same as any other classify failure.
    /// </summary>
    /// <param name="coordinates">Where the user is ("latitude,longitude"), when the phone sent it.</param>
    public Task<string?> RunWebSearchAsync(string query, string? coordinates, int maxUses, CancellationToken ct = default) => _config.Provider switch
    {
        "gemini" => RunWebSearchWithGeminiAsync(query, coordinates, ct),
        "openai" => RunWebSearchWithOpenAiAsync(query, coordinates, ct),
        "ollama" => RunWebSearchFallbackToClaudeAsync(query, coordinates, maxUses, ct),
        _ => RunWebSearchWithClaudeAsync(query, coordinates, maxUses, ct),
    };

    private async Task<string?> RunWebSearchWithClaudeAsync(string query, string? coordinates, int maxUses, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey)) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A real web search plus a written summary routinely takes longer than a classify call.
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(_config.TimeoutSeconds, 20)));

        try
        {
            using var client = new AnthropicClient { ApiKey = _config.ApiKey };
            var response = await client.Messages.Create(new MessageCreateParams
            {
                Model = _config.Model,
                MaxTokens = 1024,
                Messages = [new() { Role = Role.User, Content = SearchPrompt(query, coordinates) }],
                Tools = [new WebSearchTool20260318
                {
                    MaxUses = maxUses,
                    AllowedCallers = [WebSearchTool20260318AllowedCaller.Direct],
                }],
                ToolChoice = new ToolChoiceAny(),
            }, cancellationToken: cts.Token);

            var sb = new StringBuilder();
            foreach (var block in response.Content)
                if (block.TryPickText(out TextBlock? text))
                    sb.Append(text.Text);

            return NoneIfBlank(sb.ToString(), query);
        }
        catch (Exception ex) when (ex is AnthropicException or HttpRequestException or OperationCanceledException)
        {
            _log.Warn($"Claude web search failed for \"{query}\": {ex.Message}");
            return null;
        }
    }

    /// <summary>Google's "grounding with Google Search" — a real tool on the same generateContent
    /// endpoint classification already uses, just with tools: [{ google_search: {} }] added.</summary>
    private async Task<string?> RunWebSearchWithGeminiAsync(string query, string? coordinates, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.GeminiApiKey)) return null;

        var model = string.IsNullOrWhiteSpace(_config.GeminiModel) ? "gemini-2.5-flash" : _config.GeminiModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        var body = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = SearchPrompt(query, coordinates) } } } },
            tools = new[] { new { google_search = new { } } },
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(_config.TimeoutSeconds, 20)));

        try
        {
            var http = Http;
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
            req.Headers.Add("x-goog-api-key", _config.GeminiApiKey);
            using var resp = await http.SendAsync(req, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Warn($"Gemini web search: HTTP {(int)resp.StatusCode}: {Truncate(text)}");
                return null;
            }

            var root = JsonSerializer.Deserialize<JsonElement>(text);
            if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                return null;

            var sb = new StringBuilder();
            foreach (var candidate in candidates.EnumerateArray())
            {
                if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts))
                    continue;
                foreach (var part in parts.EnumerateArray())
                    if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        sb.Append(t.GetString());
            }

            return NoneIfBlank(sb.ToString(), query);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _log.Warn($"Gemini web search failed for \"{query}\": {ex.Message}");
            return null;
        }
    }

    /// <summary>OpenAI's web search lives only on the Responses API (POST /v1/responses) — a
    /// different endpoint and response shape than the Chat Completions API classification uses.</summary>
    private async Task<string?> RunWebSearchWithOpenAiAsync(string query, string? coordinates, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.OpenAiApiKey)) return null;

        var model = string.IsNullOrWhiteSpace(_config.OpenAiModel) ? "gpt-4o-mini" : _config.OpenAiModel.Trim();
        var body = new
        {
            model,
            input = SearchPrompt(query, coordinates),
            tools = new[] { new { type = "web_search" } },
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(_config.TimeoutSeconds, 20)));

        try
        {
            var http = Http;
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses")
            {
                Content = JsonContent.Create(body),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
            using var resp = await http.SendAsync(req, cts.Token);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _log.Warn($"OpenAI web search: HTTP {(int)resp.StatusCode}: {Truncate(text)}");
                return null;
            }

            var root = JsonSerializer.Deserialize<JsonElement>(text);
            if (!root.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array)
                return null;

            var sb = new StringBuilder();
            foreach (var item in output.EnumerateArray())
            {
                if (!item.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "message") continue;
                if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var block in content.EnumerateArray())
                    if (block.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        sb.Append(t.GetString());
            }

            return NoneIfBlank(sb.ToString(), query);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _log.Warn($"OpenAI web search failed for \"{query}\": {ex.Message}");
            return null;
        }
    }

    /// <summary>Ollama has no web access of its own — falls back to Claude when a key is set for
    /// it, regardless of Ollama being the selected classification provider; skips otherwise.</summary>
    private Task<string?> RunWebSearchFallbackToClaudeAsync(string query, string? coordinates, int maxUses, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            _log.Warn("Web search skipped: Ollama has no built-in search and no Claude key is set to fall back to");
            return Task.FromResult<string?>(null);
        }
        _log.Info("Web search: Ollama can't search the web itself — falling back to Claude");
        return RunWebSearchWithClaudeAsync(query, coordinates, maxUses, ct);
    }

    internal static string SearchPrompt(string query, string? coordinates) =>
        $"Search the web and answer concisely (2-4 sentences, no markdown formatting): {query}" +
        (coordinates is null ? "" :
            $"\n\nThe user is at about {coordinates} (latitude,longitude). Use this only if the answer depends on where " +
            "they are (weather, places nearby) and they didn't name a place; otherwise ignore it. Never quote the coordinates.");

    private string? NoneIfBlank(string text, string query)
    {
        var summary = text.Trim();
        if (summary.Length > 0) return summary;
        _log.Warn($"Web search for \"{query}\" produced no text summary");
        return null;
    }

    // ---- Claude (Anthropic Messages API, official SDK) ----------------

    private async Task<IReadOnlyDictionary<string, JsonElement>?> ClassifyWithClaudeAsync(
        string prompt, List<FieldSpec> fields, CancellationToken ct)
    {
        using var client = new AnthropicClient { ApiKey = _config.ApiKey };
        var response = await client.Messages.Create(new MessageCreateParams
        {
            Model = _config.Model,
            // The classify schema has grown (taskTitle, messagePlatform, webSearchQuery, ...) —
            // 320 was tight enough to silently truncate the tool call and drop trailing fields.
            MaxTokens = 1024,
            Messages = [new() { Role = Role.User, Content = prompt }],
            Tools = [ToAnthropicTool(fields)],
            ToolChoice = new ToolChoiceTool { Name = ClassifyToolName },
        }, cancellationToken: ct);

        foreach (var block in response.Content)
            if (block.TryPickToolUse(out ToolUseBlock? toolUse) && toolUse.Name == ClassifyToolName)
                return toolUse.Input;

        return null;
    }

    private static Tool ToAnthropicTool(List<FieldSpec> fields)
    {
        var properties = new Dictionary<string, JsonElement>();
        foreach (var f in fields)
            properties[f.Name] = BuildJsonSchema(f);

        return new Tool
        {
            Name = ClassifyToolName,
            Description = "Pick the Super Productivity project and tags for this voice-note transcription.",
            InputSchema = new InputSchema { Properties = properties, Required = fields.Select(f => f.Name).ToList() },
        };
    }

    // ---- Gemini (raw REST — no official first-party .NET SDK) ---------

    private async Task<IReadOnlyDictionary<string, JsonElement>?> ClassifyWithGeminiAsync(
        string prompt, List<FieldSpec> fields, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(_config.GeminiModel) ? "gemini-2.5-flash" : _config.GeminiModel.Trim();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        var properties = new Dictionary<string, object>();
        foreach (var f in fields)
            properties[f.Name] = BuildGeminiSchema(f);

        var body = new
        {
            contents = new[] { new { role = "user", parts = new[] { new { text = prompt } } } },
            tools = new[]
            {
                new
                {
                    functionDeclarations = new[]
                    {
                        new
                        {
                            name = ClassifyToolName,
                            description = "Pick the Super Productivity project and tags for this voice-note transcription.",
                            parameters = new { type = "OBJECT", properties, required = fields.Select(f => f.Name).ToArray() },
                        },
                    },
                },
            },
            toolConfig = new { functionCallingConfig = new { mode = "ANY", allowedFunctionNames = new[] { ClassifyToolName } } },
        };

        var http = Http;
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Add("x-goog-api-key", _config.GeminiApiKey);
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _log.Warn($"Gemini classify: HTTP {(int)resp.StatusCode}: {Truncate(text)}");
            return null;
        }

        var root = JsonSerializer.Deserialize<JsonElement>(text);
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var candidate in candidates.EnumerateArray())
        {
            if (!candidate.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts))
                continue;
            foreach (var part in parts.EnumerateArray())
                if (part.TryGetProperty("functionCall", out var fc) && fc.TryGetProperty("args", out var args))
                    return ToDict(args);
        }

        return null;
    }

    // ---- OpenAI (raw REST — Chat Completions API) ----------------------

    private async Task<IReadOnlyDictionary<string, JsonElement>?> ClassifyWithOpenAiAsync(
        string prompt, List<FieldSpec> fields, CancellationToken ct)
    {
        var model = string.IsNullOrWhiteSpace(_config.OpenAiModel) ? "gpt-4o-mini" : _config.OpenAiModel.Trim();
        var body = new
        {
            model,
            messages = new[] { new { role = "user", content = prompt } },
            tools = new[] { BuildFunctionToolWrapper(fields, strict: true) },
            tool_choice = new { type = "function", function = new { name = ClassifyToolName } },
        };

        var http = Http;
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
        {
            Content = JsonContent.Create(body),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.OpenAiApiKey);
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _log.Warn($"OpenAI classify: HTTP {(int)resp.StatusCode}: {Truncate(text)}");
            return null;
        }

        var root = JsonSerializer.Deserialize<JsonElement>(text);
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var choice in choices.EnumerateArray())
        {
            if (!choice.TryGetProperty("message", out var message) || !message.TryGetProperty("tool_calls", out var toolCalls) ||
                toolCalls.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var call in toolCalls.EnumerateArray())
            {
                if (!call.TryGetProperty("function", out var fn)) continue;
                if (fn.TryGetProperty("name", out var nameEl) && nameEl.GetString() != ClassifyToolName) continue;
                // Chat Completions returns arguments as a JSON-encoded string, not a nested object.
                if (fn.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.String &&
                    argsEl.GetString() is { Length: > 0 } argsJson)
                {
                    return ToDict(JsonSerializer.Deserialize<JsonElement>(argsJson));
                }
            }
        }

        return null;
    }

    // ---- Ollama (local, OpenAI-compatible /api/chat) -------------------

    private async Task<IReadOnlyDictionary<string, JsonElement>?> ClassifyWithOllamaAsync(
        string prompt, List<FieldSpec> fields, CancellationToken ct)
    {
        var baseUrl = OllamaClient.NormalizeUrl(_config.OllamaBaseUrl);
        var body = new
        {
            model = _config.OllamaModel,
            messages = new[] { new { role = "user", content = prompt } },
            stream = false,
            tools = new[] { BuildFunctionToolWrapper(fields, strict: false) },
        };

        var http = Http;
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/chat") { Content = JsonContent.Create(body) };
        using var resp = await http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _log.Warn($"Ollama classify: HTTP {(int)resp.StatusCode}: {Truncate(text)}");
            return null;
        }

        var root = JsonSerializer.Deserialize<JsonElement>(text);
        // Ollama can't force a tool call the way the hosted providers can — a model that ignores
        // the request (or doesn't support tools at all) simply has no tool_calls here, and this
        // falls through to null like any other classify failure.
        if (!root.TryGetProperty("message", out var message) || !message.TryGetProperty("tool_calls", out var toolCalls) ||
            toolCalls.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var call in toolCalls.EnumerateArray())
        {
            if (!call.TryGetProperty("function", out var fn)) continue;
            if (fn.TryGetProperty("name", out var nameEl) && nameEl.GetString() != ClassifyToolName) continue;
            if (fn.TryGetProperty("arguments", out var args))
                return ToDict(args);
        }

        return null;
    }

    // ---- shared: field schema, response parsing, classification -------

    private enum FieldKind { StringOrNull, StringArray, Boolean }

    private sealed record FieldSpec(string Name, FieldKind Kind, string Description);

    private const string ClassifyToolName = "classify";

    private static List<FieldSpec> BuildFieldSpecs(bool requireTags, bool includeMessage, bool includeWebSearch, bool includeMedia, bool includeHome, bool includeQuestion)
    {
        var fields = new List<FieldSpec>
        {
            new("projectId", FieldKind.StringOrNull, "id from the project list, or null if none fit well"),
            new("taskTitle", FieldKind.StringOrNull, "Always set this, no matter what isNote/isShopping/" +
                "isCalendarEvent/isMessage end up being — a Super Productivity task is created either way " +
                "and needs a real title. A short, clean title: the transcription with instruction/command " +
                "phrasing stripped (e.g. \"add a task to\", \"remind me to\", \"add to my calendar\", \"note " +
                "that\") so only the actual subject remains — e.g. \"submit expense report\" from \"add a " +
                "task to submit expense report\", or \"Tell Abbie I'll be late\" from \"send a message to " +
                "Abbie saying I'll be late\" (summarize who + what for a message, don't just repeat " +
                "messageText). Keep it close to verbatim otherwise — don't summarize or rephrase the content " +
                "itself, only strip the command wrapper. Return the transcription unchanged if there's " +
                "nothing to strip. Never return null or leave this empty."),
            new("tagIds", FieldKind.StringArray, requireTags
                ? "Required — at least one id from the tag list below. Pick the closest fit if nothing is " +
                  "a perfect match. Never return an empty array."
                : "ids from the tag list, or [] if none fit"),
            new("priority", FieldKind.StringOrNull, "\"high\", \"medium\" or \"low\". Use what the speaker " +
                "said (\"urgent\", \"asap\", \"important\", \"high priority\", \"whenever\", \"low priority\") " +
                "and otherwise infer it from context. High: a deadline today or tomorrow, something overdue, " +
                "or health, safety, money owed, or other consequences of delay. Low: \"someday\", \"at some " +
                "point\", \"when I get a chance\", nice-to-have ideas. Medium: a normal task with a looser " +
                "deadline. Null when nothing in the transcription points either way — do not invent urgency."),
            new("isNote", FieldKind.Boolean, "true if this is a note, idea, or reference to save rather " +
                "than an actionable to-do (e.g. a fact, a quote, something to remember)"),
            new("isShopping", FieldKind.Boolean, "true if this is a shopping / errands item — something to " +
                "buy or pick up (e.g. groceries, a store run, an online order)"),
            new("shoppingItems", FieldKind.StringArray, "Only when isShopping is true: one entry per " +
                "distinct item to buy, each stripped down to just the item itself — e.g. [\"bread\"] from " +
                "\"add bread to my shopping list\", or [\"bread\", \"milk\", \"eggs\"] from \"add bread, milk, " +
                "and eggs to my shopping list\". [] when isShopping is false."),
            new("shoppingMerchant", FieldKind.StringOrNull, "Only when isShopping is true and a specific " +
                "store or merchant was named — e.g. \"Home Depot\" from \"I need to buy some nails at home " +
                "depot\". Use the merchant's normal name/capitalization. Null when isShopping is false or no " +
                "merchant was mentioned."),
        };

        if (requireTags)
            fields.Add(new("joplinTagIds", FieldKind.StringArray, "Required when isNote is true — at least " +
                "one id from the Joplin tags list below (closest fit if nothing is perfect). Use [] when " +
                "isNote is false."));

        fields.Add(new("isCalendarEvent", FieldKind.Boolean, "true if this describes something happening at " +
            "a specific date/time — a calendar event (e.g. \"dinner with parents on the 18th at 5pm\", " +
            "\"doctor appointment next Tuesday at 10am\") rather than an open-ended to-do."));
        fields.Add(new("eventTitle", FieldKind.StringOrNull, "Required when isCalendarEvent is true: a " +
            "short event title, e.g. \"Dinner with parents\". Null otherwise."));
        fields.Add(new("eventStart", FieldKind.StringOrNull, "Required when isCalendarEvent is true: the " +
            "event's start date/time as ISO 8601 with a UTC offset, e.g. \"2026-09-18T17:00:00-06:00\" — " +
            "resolve relative dates (\"the 18th\", \"next Tuesday\") against the reference time given below. " +
            "Null otherwise."));
        fields.Add(new("eventEnd", FieldKind.StringOrNull, "Only if an explicit end time or duration was " +
            "mentioned, same ISO 8601 format as eventStart. Null otherwise — a 1-hour default is used."));
        fields.Add(new("eventAllDay", FieldKind.Boolean, "true only when isCalendarEvent is true and no " +
            "specific time was given — just a date (e.g. \"mom's birthday is the 20th\"). Otherwise false."));

        if (includeMessage)
        {
            fields.Add(new("isMessage", FieldKind.Boolean, "true if this is a request to send a chat " +
                "message to a specific person — e.g. \"send a message to Abbie say hello\", \"tell Abbie " +
                "I'll be late\", \"text Abbie hello\". False for anything else, including messages the user " +
                "is just describing or recalling rather than asking to send right now."));
            fields.Add(new("messageRecipient", FieldKind.StringOrNull, "Required when isMessage is true: " +
                "just the recipient's name, e.g. \"Abbie\" from \"send a message to Abbie say hello\". Null " +
                "otherwise."));
            fields.Add(new("messageText", FieldKind.StringOrNull, "Required when isMessage is true: just " +
                "the message content to send, stripped of phrasing like \"send a message to X say\" or " +
                "\"tell X\" — e.g. \"hello\" from \"send a message to Abbie say hello\". Null otherwise."));
            fields.Add(new("messagePlatform", FieldKind.StringOrNull, "Only when isMessage is true and a " +
                "specific messaging app was named, e.g. \"telegram\", \"whatsapp\", \"signal\", \"imessage\", " +
                "\"google messages\", \"instagram\" — from phrasing like \"message Abbie on Telegram\" or " +
                "\"text Abbie on WhatsApp\". Null when no platform was mentioned."));
        }

        if (includeWebSearch)
        {
            fields.Add(new("isWebSearch", FieldKind.Boolean, "true if this is a request to search the web " +
                "or look something up right now — e.g. \"search the web for\", \"google\", \"look up\", " +
                "\"what is the latest version of X\", \"find out how much Y costs\". False for anything the " +
                "user already knows and is just noting down, or a to-do that merely mentions researching " +
                "something later rather than asking for the answer right now."));
            fields.Add(new("webSearchQuery", FieldKind.StringOrNull, "Required when isWebSearch is true: " +
                "just the search query itself, stripped of phrasing like \"search the web for\" or " +
                "\"google\" — e.g. \"latest stable Rust version\" from \"search the web for the latest " +
                "stable Rust version\". Null otherwise."));
        }

        if (includeMedia)
        {
            fields.Add(new("mediaKind", FieldKind.StringOrNull, "\"series\" if this is a request to add a TV " +
                "show / series to the library (e.g. \"add Severance to Sonarr\", \"download the show Andor\"), " +
                "\"movie\" if it is a request to add a movie (e.g. \"get me the movie Dune Part Two\", \"add " +
                "Alien to Radarr\"). Null for anything else, including merely mentioning or recommending a title."));
            fields.Add(new("mediaTitle", FieldKind.StringOrNull, "Required when mediaKind is set: just the " +
                "show or movie title, stripped of phrasing like \"add\" or \"to Sonarr\" — e.g. \"Severance\". " +
                "Null otherwise."));
        }

        if (includeQuestion)
        {
            fields.Add(new("isQuestion", FieldKind.Boolean, "true if the user is asking a question they want " +
                "answered right now — e.g. \"will it rain tomorrow?\", \"how tall is Mount Everest\". False for " +
                "to-dos, notes, commands, or a question that is just a reminder to look something up later."));
            fields.Add(new("questionText", FieldKind.StringOrNull, "Required when isQuestion is true: the " +
                "question itself, cleaned up and self-contained (keep any place or time it mentions). Null otherwise."));
        }

        if (includeHome)
        {
            fields.Add(new("homeAction", FieldKind.StringOrNull, "One of " + string.Join(", ", HomeAssistantClient.Actions) +
                " if this is a command to control a device right now — e.g. \"turn off the kitchen lights\" is " +
                "turn_off, \"open the garage\" is open, \"activate movie night\" is turn_on. Null for anything else, " +
                "including a to-do that merely mentions a device (\"buy new lights\")."));
            fields.Add(new("homeAnswer", FieldKind.StringOrNull, "Only when the user asks a question about the " +
                "current state of something in the home (e.g. \"is the garage door open?\", \"is anyone home?\"): a " +
                "short natural answer using ONLY the states in the Home Assistant entities list, e.g. \"Yes, the " +
                "main garage door is open\". Say so plainly if the list doesn't cover it. Null for anything else."));
            fields.Add(new("homeEntityIds", FieldKind.StringArray, "Required when homeAction is set: ids from the " +
                "Home Assistant entities list below that the command refers to (e.g. every light in the kitchen). " +
                "Only ids that appear in the list. [] otherwise."));
        }

        return fields;
    }

    /// <summary>Standard (lowercase) JSON Schema for one field — used by Claude, OpenAI, and
    /// Ollama, all of which accept the plain JSON Schema <c>["string","null"]</c> union-type
    /// idiom for optional fields.</summary>
    private static JsonElement BuildJsonSchema(FieldSpec f) => f.Kind switch
    {
        FieldKind.StringOrNull => JsonSerializer.SerializeToElement(new
        {
            type = new[] { "string", "null" },
            description = f.Description,
        }),
        FieldKind.Boolean => JsonSerializer.SerializeToElement(new { type = "boolean", description = f.Description }),
        FieldKind.StringArray => JsonSerializer.SerializeToElement(new
        {
            type = "array",
            items = new { type = "string" },
            description = f.Description,
        }),
        _ => throw new InvalidOperationException($"Unhandled field kind {f.Kind}"),
    };

    /// <summary>Gemini's Schema object uses UPPERCASE type names and a separate boolean
    /// <c>nullable</c> flag instead of the <c>["string","null"]</c> union-type idiom the other
    /// three providers accept — a real, documented structural difference, not a style choice.</summary>
    private static object BuildGeminiSchema(FieldSpec f) => f.Kind switch
    {
        FieldKind.StringOrNull => new { type = "STRING", nullable = true, description = f.Description },
        FieldKind.Boolean => new { type = "BOOLEAN", description = f.Description },
        FieldKind.StringArray => new { type = "ARRAY", items = new { type = "STRING" }, description = f.Description },
        _ => throw new InvalidOperationException($"Unhandled field kind {f.Kind}"),
    };

    /// <summary>OpenAI Chat Completions / Ollama <c>/api/chat</c> tool wrapper — both use the
    /// same <c>{type:"function", function:{...}}</c> shape and standard JSON Schema types.
    /// <paramref name="strict"/> adds OpenAI's Structured Outputs constraints (<c>strict</c> +
    /// <c>additionalProperties: false</c>); Ollama ignores unknown fields, so it's left off there
    /// rather than assumed supported.</summary>
    private static object BuildFunctionToolWrapper(List<FieldSpec> fields, bool strict)
    {
        var properties = new Dictionary<string, JsonElement>();
        foreach (var f in fields)
            properties[f.Name] = BuildJsonSchema(f);

        object parameters = strict
            ? new
            {
                type = "object",
                properties,
                required = fields.Select(f => f.Name).ToArray(),
                additionalProperties = false,
            }
            : new
            {
                type = "object",
                properties,
                required = fields.Select(f => f.Name).ToArray(),
            };

        // Target-typed so the compiler can box each anonymous type to `object` independently —
        // used as an object-initializer value below, the ternary would otherwise need the two
        // (structurally different) branches to share a type on their own.
        object function = strict
            ? new
            {
                name = ClassifyToolName,
                description = "Pick the Super Productivity project and tags for this voice-note transcription.",
                parameters,
                strict = true,
            }
            : new
            {
                name = ClassifyToolName,
                description = "Pick the Super Productivity project and tags for this voice-note transcription.",
                parameters,
            };

        return new { type = "function", function };
    }

    private static IReadOnlyDictionary<string, JsonElement> ToDict(JsonElement obj)
    {
        var dict = new Dictionary<string, JsonElement>();
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var prop in obj.EnumerateObject())
                dict[prop.Name] = prop.Value;
        return dict;
    }

    private static string Truncate(string s, int n = 300) => s.Length <= n ? s : s[..n] + "…";

    private Classification BuildClassification(
        IReadOnlyDictionary<string, JsonElement> input, IReadOnlyList<SpNamedItem> projects, IReadOnlyList<SpNamedItem> tags,
        IReadOnlyList<SpNamedItem> joplinTags, bool requireTags, bool includeMessage, bool includeWebSearch, bool includeMedia,
        IReadOnlyList<HomeAssistantClient.Entity> homeEntities, bool includeQuestion)
    {
        var projectId = input.TryGetValue("projectId", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
        var taskTitle = input.TryGetValue("taskTitle", out var ttEl) && ttEl.ValueKind == JsonValueKind.String
            ? ttEl.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(taskTitle)) taskTitle = null;
        var tagIds = ReadStringArray(input, "tagIds");
        var isNote = input.TryGetValue("isNote", out var nEl) && nEl.ValueKind == JsonValueKind.True;
        var isShopping = input.TryGetValue("isShopping", out var sEl) && sEl.ValueKind == JsonValueKind.True;
        var shoppingItems = ReadStringArray(input, "shoppingItems");
        var shoppingMerchant = input.TryGetValue("shoppingMerchant", out var smEl) && smEl.ValueKind == JsonValueKind.String
            ? smEl.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(shoppingMerchant)) shoppingMerchant = null;
        // Super Productivity stores priority as 1 (Low) / 2 (Medium) / 3 (High).
        int? priority = input.TryGetValue("priority", out var prEl) && prEl.ValueKind == JsonValueKind.String
            ? prEl.GetString()?.Trim().ToLowerInvariant() switch { "low" => 1, "medium" => 2, "high" => 3, _ => null }
            : null;
        var joplinTagIds = requireTags ? ReadStringArray(input, "joplinTagIds") : new List<string>();

        var isCalendarEvent = input.TryGetValue("isCalendarEvent", out var ceEl) && ceEl.ValueKind == JsonValueKind.True;
        var eventTitle = input.TryGetValue("eventTitle", out var etEl) && etEl.ValueKind == JsonValueKind.String
            ? etEl.GetString()
            : null;
        var eventStart = ReadDateTimeOffset(input, "eventStart");
        var eventEnd = ReadDateTimeOffset(input, "eventEnd");
        var eventAllDay = input.TryGetValue("eventAllDay", out var adEl) && adEl.ValueKind == JsonValueKind.True;

        // A calendar event needs at least a title and a start time to be usable.
        if (isCalendarEvent && (eventTitle is null || eventStart is null))
            isCalendarEvent = false;

        var isMessage = false;
        string? messageRecipient = null;
        string? messageText = null;
        string? messagePlatform = null;
        if (includeMessage)
        {
            isMessage = input.TryGetValue("isMessage", out var imEl) && imEl.ValueKind == JsonValueKind.True;
            messageRecipient = input.TryGetValue("messageRecipient", out var mrEl) && mrEl.ValueKind == JsonValueKind.String
                ? mrEl.GetString()
                : null;
            messageText = input.TryGetValue("messageText", out var mtEl) && mtEl.ValueKind == JsonValueKind.String
                ? mtEl.GetString()
                : null;
            messagePlatform = input.TryGetValue("messagePlatform", out var mpEl) && mpEl.ValueKind == JsonValueKind.String
                ? mpEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(messagePlatform)) messagePlatform = null;
            // A message needs both a recipient and something to say to be usable.
            if (isMessage && (string.IsNullOrWhiteSpace(messageRecipient) || string.IsNullOrWhiteSpace(messageText)))
                isMessage = false;
        }

        var isWebSearch = false;
        string? webSearchQuery = null;
        if (includeWebSearch)
        {
            isWebSearch = input.TryGetValue("isWebSearch", out var wsEl) && wsEl.ValueKind == JsonValueKind.True;
            webSearchQuery = input.TryGetValue("webSearchQuery", out var wqEl) && wqEl.ValueKind == JsonValueKind.String
                ? wqEl.GetString()
                : null;
            // A search needs an actual query to be usable.
            if (isWebSearch && string.IsNullOrWhiteSpace(webSearchQuery))
                isWebSearch = false;
        }

        string? mediaKind = null;
        string? mediaTitle = null;
        if (includeMedia)
        {
            mediaKind = input.TryGetValue("mediaKind", out var mkEl) && mkEl.ValueKind == JsonValueKind.String
                ? mkEl.GetString()?.Trim().ToLowerInvariant()
                : null;
            mediaTitle = input.TryGetValue("mediaTitle", out var mtlEl) && mtlEl.ValueKind == JsonValueKind.String
                ? mtlEl.GetString()?.Trim()
                : null;
            // Needs a recognised kind and an actual title to be usable.
            if (mediaKind is not ("series" or "movie") || string.IsNullOrWhiteSpace(mediaTitle))
                mediaKind = mediaTitle = null;
        }

        var isQuestion = false;
        string? questionText = null;
        if (includeQuestion)
        {
            isQuestion = input.TryGetValue("isQuestion", out var iqEl) && iqEl.ValueKind == JsonValueKind.True;
            questionText = input.TryGetValue("questionText", out var qtEl) && qtEl.ValueKind == JsonValueKind.String
                ? qtEl.GetString()?.Trim()
                : null;
            // An answer needs an actual question to look up.
            if (isQuestion && string.IsNullOrWhiteSpace(questionText)) isQuestion = false;
        }

        string? homeAnswer = null;
        string? homeAction = null;
        var homeEntityIds = new List<string>();
        if (homeEntities.Count > 0)
        {
            homeAction = input.TryGetValue("homeAction", out var haEl) && haEl.ValueKind == JsonValueKind.String
                ? haEl.GetString()?.Trim().ToLowerInvariant()
                : null;
            // Only ids really in the list, and only combinations Home Assistant allows for them.
            homeEntityIds = ReadStringArray(input, "homeEntityIds")
                .Where(id => homeEntities.Any(e => e.Id == id) && homeAction is not null && HomeAssistantClient.IsAllowed(id, homeAction))
                .Distinct().ToList();
            if (homeEntityIds.Count == 0) homeAction = null;
            homeAnswer = input.TryGetValue("homeAnswer", out var haEl2) && haEl2.ValueKind == JsonValueKind.String
                ? haEl2.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(homeAnswer)) homeAnswer = null;
        }

        var resolvedProjectId = projectId is not null && projects.Any(p => p.Id == projectId) ? projectId : null;
        var resolvedTagIds = tagIds.Where(t => tags.Any(x => x.Id == t)).ToList();
        var resolvedJoplinTagIds = joplinTagIds.Where(t => joplinTags.Any(x => x.Id == t)).ToList();

        _log.Info($"AI classify: project={resolvedProjectId ?? "(none)"}, taskTitle={taskTitle ?? "(unchanged)"}, " +
                  $"tags=[{string.Join(',', resolvedTagIds)}], isNote={isNote}, isShopping={isShopping}, " +
                  $"shoppingItems=[{string.Join(',', shoppingItems)}]" + (isShopping ? $", shoppingMerchant={shoppingMerchant ?? "(none)"}" : "") +
                  $", joplinTags=[{string.Join(',', resolvedJoplinTagIds)}], " +
                  $"isCalendarEvent={isCalendarEvent}" + (isCalendarEvent ? $", eventStart={eventStart:O}" : "") +
                  $", isMessage={isMessage}" + (isMessage ? $", messageRecipient={messageRecipient}, messagePlatform={messagePlatform ?? "(any)"}" : "") +
                  $", isWebSearch={isWebSearch}" + (isWebSearch ? $", webSearchQuery={webSearchQuery}" : "") +
                  (mediaKind is not null ? $", media={mediaKind}:{mediaTitle}" : "") +
                  (homeAction is not null ? $", home={homeAction}:[{string.Join(',', homeEntityIds)}]" : "") +
                  (isQuestion ? $", question={questionText}" : "") +
                  (homeAnswer is not null ? $", homeAnswer={homeAnswer}" : ""));

        return new Classification(resolvedProjectId, resolvedTagIds, taskTitle, isNote, isShopping, shoppingItems, resolvedJoplinTagIds,
            isCalendarEvent, eventTitle, eventStart, eventEnd, eventAllDay, isMessage, messageRecipient, messageText, messagePlatform,
            isWebSearch, webSearchQuery, shoppingMerchant, priority, mediaKind, mediaTitle, homeAction, homeEntityIds, isQuestion, questionText, homeAnswer);
    }

    private static DateTimeOffset? ReadDateTimeOffset(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        if (input.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(el.GetString(), null, System.Globalization.DateTimeStyles.None, out var dt))
        {
            return dt;
        }
        return null;
    }

    private static List<string> ReadStringArray(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        var result = new List<string>();
        if (input.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    result.Add(s.Trim());
        }
        return result;
    }

    private static string BuildPrompt(
        string transcription, IReadOnlyList<SpNamedItem> projects, IReadOnlyList<SpNamedItem> tags,
        IReadOnlyList<SpNamedItem> joplinTags, bool requireTags, DateTimeOffset referenceTime, bool includeMessage,
        bool includeWebSearch, bool includeMedia, IReadOnlyList<HomeAssistantClient.Entity> homeEntities, bool includeQuestion)
    {
        var sb = new StringBuilder();
        sb.Append("You are filing a voice-note transcription into Super Productivity. ");
        sb.Append("Pick the single best-fitting project from the list below, based on its title. ");
        sb.Append("Only use ids that appear in the lists given. ");
        sb.Append("If no project fits well, return null for projectId — do not force a match. ");
        sb.Append("Always set taskTitle to a clean, short title with instruction phrasing stripped (see its " +
                  "description) — this becomes the Super Productivity task's actual title regardless of " +
                  "whatever else this transcription turns out to be (note, shopping item, event, message).\n");

        if (requireTags)
            sb.Append("You must also pick at least one tag for tagIds — the closest fit if nothing is a " +
                      "perfect match. Never return an empty array for tagIds.\n");
        else
            sb.Append("Pick zero or more fitting tags for tagIds, or [] if none fit — do not force a match.\n");

        sb.Append("Also decide whether this is a note to save (a fact, idea, or reference) rather than an ");
        sb.Append("actionable to-do, and set isNote accordingly. Separately, set isShopping if this is a ");
        sb.Append("shopping or errands item — something to buy or pick up. When isShopping is true, also set ");
        sb.Append("shoppingItems to one entry per distinct item, each stripped of phrasing like \"add to my ");
        sb.Append("shopping list\" or \"I need to pick up\" — e.g. [\"bread\"], or [\"bread\", \"milk\", \"eggs\"] ");
        sb.Append("when more than one item is mentioned, so each becomes its own task.\n");

        if (requireTags)
            sb.Append("When isNote is true, you must also pick at least one tag for joplinTagIds from the " +
                      "Joplin tags list below — the closest fit if nothing is perfect. Use [] when isNote is false.\n");

        sb.Append("Also set priority from what the speaker said or from context — deadlines relative to the ");
        sb.Append("reference time below, and how much delay would matter (see its description). Null when ");
        sb.Append("nothing points either way.\n");

        sb.Append("Also decide whether this describes a calendar event — something happening at a specific ");
        sb.Append("date/time — and set isCalendarEvent, eventTitle, eventStart, eventEnd, and eventAllDay ");
        sb.Append("accordingly (see their descriptions); this also sets the due date on the Super Productivity ");
        sb.Append("task itself. Right now it is ");
        sb.Append(referenceTime.ToString("yyyy-MM-dd HH:mm zzz")).Append(" (").Append(referenceTime.ToString("dddd"));
        sb.Append(") — resolve relative dates like \"the 18th\", \"tomorrow\", or \"next Tuesday\" against this.\n");

        if (includeMessage)
            sb.Append("Also decide whether this is a request to send a chat message to someone right now " +
                      "(e.g. \"send a message to Abbie say hello\", \"tell Abbie I'll be late\") and set " +
                      "isMessage, messageRecipient, messageText, and messagePlatform accordingly (see their " +
                      "descriptions) — messagePlatform only when a specific app like Telegram or WhatsApp was named.\n");

        if (includeWebSearch)
            sb.Append("Also decide whether this is a request to search the web / look something up right " +
                      "now (e.g. \"search the web for\", \"google\", \"what is the latest version of X\") " +
                      "and set isWebSearch and webSearchQuery accordingly (see their descriptions).\n");

        if (includeMedia)
            sb.Append("Also decide whether this is a request to add a TV show or a movie to the media " +
                      "library (e.g. \"add Severance to Sonarr\", \"get me the movie Dune\") and set " +
                      "mediaKind and mediaTitle accordingly (see their descriptions).\n");

        if (includeQuestion)
            sb.Append("Also decide whether this is a question the user wants answered right now (e.g. " +
                      "\"will it rain tomorrow?\"; a question about the state of something in the home is answered " +
                      "through homeAnswer instead) and set isQuestion and questionText accordingly (see their " +
                      "descriptions). A \"search the web for X\" request is a web search, not a question.\n");

        if (homeEntities.Count > 0)
            sb.Append("Also decide whether this is a command to control a smart-home device right now " +
                      "(e.g. \"turn off the kitchen lights\") and set homeAction and homeEntityIds accordingly " +
                      "(see their descriptions). If instead it asks about the current state of something at home " +
                      "(\"is the garage door open?\"), set homeAnswer.\n");

        sb.Append('\n');
        sb.Append("Projects:\n");
        if (projects.Count == 0) sb.Append("(none)\n");
        foreach (var p in projects) sb.Append("- ").Append(p.Id).Append(": ").Append(p.Title).Append('\n');

        sb.Append("\nTags:\n");
        if (tags.Count == 0) sb.Append("(none)\n");
        foreach (var t in tags) sb.Append("- ").Append(t.Id).Append(": ").Append(t.Title).Append('\n');

        if (requireTags)
        {
            sb.Append("\nJoplin tags:\n");
            if (joplinTags.Count == 0) sb.Append("(none)\n");
            foreach (var t in joplinTags) sb.Append("- ").Append(t.Id).Append(": ").Append(t.Title).Append('\n');
        }

        if (homeEntities.Count > 0)
        {
            sb.Append("\nHome Assistant entities (current state in brackets):\n");
            foreach (var e in homeEntities)
                sb.Append("- ").Append(e.Id).Append(": ").Append(e.Name).Append(" [").Append(e.State).Append("]\n");
        }

        sb.Append("\nTranscription:\n").Append(transcription);
        return sb.ToString();
    }
}
