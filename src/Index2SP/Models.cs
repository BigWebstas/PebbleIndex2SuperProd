using System.Text.Json.Serialization;

namespace Index2SP;

/// <summary>
/// The fields Pebble Index 01 sends in its webhook (read by <see cref="WebhookBody"/>).
/// See https://help.repebble.com/en/articles/15724406
/// </summary>
public sealed record PebblePayload
{
    /// <summary>Transcribed voice note. May be absent if the webhook is configured "audio only".</summary>
    public string? Transcription { get; init; }

    /// <summary>Milliseconds since Unix epoch, as sent. Always present.</summary>
    public long? RecordedAtMs { get; init; }

    /// <summary>Device identifier, e.g. "ring". Always present.</summary>
    public string? Client { get; init; }

    /// <summary>True when an "audio" file part was included (we don't persist it, just note it).</summary>
    public bool HasAudio { get; init; }

    /// <summary>Size in bytes from the X-Audio-Size header, when present.</summary>
    public long? AudioSizeBytes { get; init; }

    /// <summary>Where the phone was, rounded by it to about 100 m. Only sent with "Include location"
    /// on, and not when the phone has no recent fix. Set together with <see cref="Longitude"/>.</summary>
    public double? Latitude { get; init; }

    public double? Longitude { get; init; }

    /// <summary>"51.507,-0.128", or null without a location.</summary>
    [JsonIgnore]
    public string? Coordinates => Latitude is { } lat && Longitude is { } lon
        ? FormattableString.Invariant($"{lat},{lon}") : null;

    public DateTimeOffset? RecordedAt =>
        RecordedAtMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
}

/// <summary>
/// Body for POST {SuperProductivity}/tasks. Only fields the Local REST API accepts as writable.
/// Nulls are omitted so we never send an explicit null the API might reject.
/// </summary>
public sealed class SpTaskRequest
{
    [JsonPropertyName("title")]
    public required string Title { get; set; }

    [JsonPropertyName("notes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; set; }

    [JsonPropertyName("projectId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectId { get; set; }

    [JsonPropertyName("tagIds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? TagIds { get; set; }

    /// <summary>Estimated duration in milliseconds (Super Productivity's own unit for this field).</summary>
    [JsonPropertyName("timeEstimate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TimeEstimate { get; set; }

    /// <summary>Super Productivity's numeric task priority: 1 = Low, 2 = Medium, 3 = High.</summary>
    [JsonPropertyName("priority")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Priority { get; set; }

    /// <summary>Date-only due date ("yyyy-MM-dd"), for an all-day item. Mutually exclusive with
    /// <see cref="DueWithTime"/> in practice — set one or the other, not both.</summary>
    [JsonPropertyName("dueDay")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DueDay { get; set; }

    /// <summary>Due date/time as Unix epoch milliseconds (UTC), for a specifically-timed item.</summary>
    [JsonPropertyName("dueWithTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DueWithTime { get; set; }

    /// <summary>Required alongside <see cref="DueWithTime"/> — Super Productivity's own tasks
    /// carry this whenever a specific time (not just a date) is set.</summary>
    [JsonPropertyName("hasPlannedTime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasPlannedTime { get; set; }
}

/// <summary>Standard Super Productivity response envelope: { ok, data?, error? }.</summary>
public sealed class SpEnvelope
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("data")] public System.Text.Json.JsonElement Data { get; set; }
    [JsonPropertyName("error")] public SpError? Error { get; set; }

    public sealed class SpError
    {
        [JsonPropertyName("code")] public string? Code { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
    }
}

/// <param name="State">"ok", "down" or "unknown" (not checked yet).</param>
/// <param name="Message">What the last check said: the error when down.</param>
public sealed record ServiceHealth(string Name, string State, string? Message = null, DateTimeOffset? CheckedAt = null);

/// <summary>One choice of a <see cref="SettingView"/>.</summary>
public sealed record SettingOption(string Value, string Label);

/// <summary>A setting as shown on the timeline page.</summary>
/// <param name="Kind">"toggle" (Value is "true" or "false") or "choice" (Value is one of Options).</param>
public sealed record SettingView(string Key, string Group, string Label, string Kind, string Value,
    IReadOnlyList<SettingOption>? Options = null, string? Hint = null);

/// <summary>An id/title pair from GET /projects or GET /tags.</summary>
public sealed record SpNamedItem(string Id, string Title);

/// <summary>
/// One task waiting in the disk-backed outbox because Super Productivity could not be reached
/// when its webhook arrived. Serialized as a JSON file under %APPDATA%\Index2SP\outbox\.
/// </summary>
public sealed class OutboxItem
{
    /// <summary>Sortable id — also the file name stem. Chronological order = delivery order.</summary>
    public string Id { get; set; } = "";

    public DateTimeOffset EnqueuedAt { get; set; }

    /// <summary>Delivery attempts made so far (0 until the first retry pass touches it).</summary>
    public int Attempts { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    public string? LastError { get; set; }

    /// <summary>The task to create, already carrying the configured project / default tags.</summary>
    public SpTaskRequest Task { get; set; } = null!;
}
