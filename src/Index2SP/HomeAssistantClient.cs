using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Index2SP;

/// <summary>
/// Thin client for Home Assistant's REST API. Used only as an additional, best-effort destination
/// for transcriptions the AI classifier reads as "turn off the kitchen lights" — it never replaces
/// the Super Productivity task. Because a spoken sentence drives real devices, only the domains
/// and services in <see cref="Services"/> can be controlled (a few more domains are readable) — nothing the AI returns is forwarded as-is.
/// </summary>
public sealed class HomeAssistantClient : IDisposable
{
    /// <summary>Actions the AI may ask for, by domain → the HA service each one calls. Anything not
    /// listed (locks, alarms, climate, arbitrary services) is deliberately unreachable.</summary>
    private static readonly Dictionary<string, Dictionary<string, string>> Services = new()
    {
        ["light"] = Standard,
        ["switch"] = Standard,
        ["fan"] = Standard,
        ["input_boolean"] = Standard,
        ["cover"] = new() { ["open"] = "open_cover", ["close"] = "close_cover" },
        ["scene"] = new() { ["turn_on"] = "turn_on" },
        ["script"] = new() { ["turn_on"] = "turn_on" },
    };

    private static Dictionary<string, string> Standard => new()
    {
        ["turn_on"] = "turn_on", ["turn_off"] = "turn_off", ["toggle"] = "toggle",
    };

    /// <summary>Domains whose current state can be read to answer a question ("is the garage door
    /// open?") but that can never be controlled — they have no entry in <see cref="Services"/>.</summary>
    private static readonly HashSet<string> ReadOnlyDomains = new() { "binary_sensor", "lock", "climate", "person" };

    public sealed record Entity(string Id, string Name, string State);

    /// <param name="Radius">In metres.</param>
    public sealed record Zone(string Name, double Latitude, double Longitude, double Radius)
    {
        /// <summary>The phone rounds to 3 decimals, which moves a point by up to about 80 m.</summary>
        private const double RoundingMetres = 80;

        /// <summary>The name of the zone a rounded location is in, or null. A zone that contains the
        /// point beats one that only might, then the smaller zone wins.</summary>
        public static string? NameAt(IEnumerable<Zone> zones, double latitude, double longitude) => zones
            .Select(z => (Zone: z, Outside: Math.Max(0, z.MetresTo(latitude, longitude) - z.Radius)))
            .Where(z => z.Outside <= RoundingMetres)
            .OrderBy(z => z.Outside).ThenBy(z => z.Zone.Radius)
            .Select(z => z.Zone.Name).FirstOrDefault();

        private double MetresTo(double latitude, double longitude)
        {
            static double Rad(double degrees) => degrees * Math.PI / 180;
            var a = Math.Pow(Math.Sin(Rad(latitude - Latitude) / 2), 2) +
                Math.Cos(Rad(Latitude)) * Math.Cos(Rad(latitude)) * Math.Pow(Math.Sin(Rad(longitude - Longitude) / 2), 2);
            return 2 * 6_371_000 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
        }
    }

    public static readonly IReadOnlyList<string> Actions = new[] { "turn_on", "turn_off", "toggle", "open", "close" };

    private readonly HttpClient _http;
    private readonly AppConfig.HomeAssistantConfig _config;

    public HomeAssistantClient(AppConfig.HomeAssistantConfig config)
    {
        _config = config;
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = new Uri(config.BaseUrl + "/"),
            Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds),
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.AccessToken);
    }

    /// <summary>Entities (id, friendly name, current state) in the controllable and read-only domains above.</summary>
    public async Task<IReadOnlyList<Entity>> GetEntitiesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/states", ct);
        Check(resp, "GET /api/states");

        var root = JsonSerializer.Deserialize<JsonElement>(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<Entity>();
        if (root.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in root.EnumerateArray())
        {
            if (!el.TryGetProperty("entity_id", out var idEl) || idEl.GetString() is not { Length: > 0 } id) continue;
            var domain = DomainOf(id);
            if (!Services.ContainsKey(domain) && !ReadOnlyDomains.Contains(domain)) continue;
            var name = el.TryGetProperty("attributes", out var attrs) && attrs.TryGetProperty("friendly_name", out var nEl)
                ? nEl.GetString()
                : null;
            var state = el.TryGetProperty("state", out var sEl) ? sEl.GetString() : null;
            list.Add(new Entity(id, string.IsNullOrWhiteSpace(name) ? id : name!, state ?? "unknown"));
        }
        return list;
    }

    /// <summary>The zones on the Home Assistant map. Passive ones are left out: Home Assistant itself
    /// never says anyone is in them.</summary>
    public async Task<IReadOnlyList<Zone>> GetZonesAsync(CancellationToken ct = default)
    {
        using var resp = await _http.GetAsync("api/states", ct);
        Check(resp, "GET /api/states");

        var root = JsonSerializer.Deserialize<JsonElement>(await resp.Content.ReadAsStringAsync(ct));
        var zones = new List<Zone>();
        if (root.ValueKind != JsonValueKind.Array) return zones;

        foreach (var el in root.EnumerateArray())
        {
            if (!el.TryGetProperty("entity_id", out var idEl) || idEl.GetString() is not { } id || DomainOf(id) != "zone") continue;
            if (!el.TryGetProperty("attributes", out var attrs)) continue;
            if (attrs.TryGetProperty("passive", out var passive) && passive.ValueKind == JsonValueKind.True) continue;
            if (Number(attrs, "latitude") is not { } lat || Number(attrs, "longitude") is not { } lon) continue;
            var name = attrs.TryGetProperty("friendly_name", out var nEl) ? nEl.GetString() : null;
            zones.Add(new Zone(string.IsNullOrWhiteSpace(name) ? id : name, lat, lon, Number(attrs, "radius") ?? 100));
        }
        return zones;
    }

    private static double? Number(JsonElement attrs, string name) =>
        attrs.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    /// <summary>Whether <paramref name="action"/> may be applied to <paramref name="entityId"/>.</summary>
    public static bool IsAllowed(string entityId, string action) =>
        Services.TryGetValue(DomainOf(entityId), out var actions) && actions.ContainsKey(action);

    public async Task CallAsync(string entityId, string action, CancellationToken ct = default)
    {
        if (!IsAllowed(entityId, action))
            throw new HomeAssistantApiException($"\"{action}\" isn't allowed on {entityId}.");

        var domain = DomainOf(entityId);
        var path = $"api/services/{domain}/{Services[domain][action]}";
        using var resp = await _http.PostAsJsonAsync(path, new { entity_id = entityId }, ct);
        Check(resp, $"POST /{path}");
    }

    /// <summary>Speaks the configured intro followed by <paramref name="words"/>.</summary>
    public Task<bool> YellAsync(string words, CancellationToken ct = default) =>
        SpeakAsync(_config.YellIntro.Length == 0 ? words : $"{_config.YellIntro} {words}", ct);

    /// <summary>Speaks <paramref name="message"/> through the configured yell script. Returns false
    /// when the configured "disabled by" entity is on, so nothing was said.</summary>
    public async Task<bool> SpeakAsync(string message, CancellationToken ct = default)
    {
        var script = _config.YellScript;
        if (DomainOf(script) != "script")
            throw new HomeAssistantApiException($"Yell script \"{script}\" isn't a script entity (expected script.something).");

        if (_config.YellDisabledBy.Length > 0 && await GetStateAsync(_config.YellDisabledBy, ct) == "on")
            return false;

        // script.turn_on answers 200 even for a script that doesn't exist, so check first.
        await GetStateAsync(script, ct);

        // turn_on rather than calling the script directly: a direct call only returns once the
        // script has finished, which for a speech script can outlast our timeout.
        using var resp = await _http.PostAsJsonAsync("api/services/script/turn_on",
            new { entity_id = script, variables = new { message, person = "n/a" } }, ct);
        Check(resp, "POST /api/services/script/turn_on");
        return true;
    }

    private async Task<string?> GetStateAsync(string entityId, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"api/states/{Uri.EscapeDataString(entityId)}", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new HomeAssistantApiException($"Home Assistant has no entity {entityId}.");
        Check(resp, $"GET /api/states/{entityId}");
        var root = JsonSerializer.Deserialize<JsonElement>(await resp.Content.ReadAsStringAsync(ct));
        return root.TryGetProperty("state", out var s) ? s.GetString() : null;
    }

    public async Task<string> TestAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("api/", ct);
            Check(resp, "GET /api/");
            return $"OK — Home Assistant reachable at {_config.BaseUrl}";
        }
        catch (HttpRequestException)
        {
            throw new HomeAssistantApiException($"Cannot reach Home Assistant at {_config.BaseUrl}.");
        }
    }

    private static string DomainOf(string entityId) => entityId.Split('.', 2)[0];

    private static void Check(HttpResponseMessage resp, string what)
    {
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            throw new HomeAssistantApiException("Home Assistant rejected the access token (Profile → Security → Long-lived access tokens).");
        if (!resp.IsSuccessStatusCode)
            throw new HomeAssistantApiException($"Home Assistant returned HTTP {(int)resp.StatusCode} on {what}.");
    }

    public void Dispose() => _http.Dispose();
}

public sealed class HomeAssistantApiException(string message) : Exception(message);
