using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Index2SP;

/// <summary>
/// A webhook body as sent by the Pebble app: multipart/form-data, or application/json with
/// "Send as JSON" on. Both carry the same field names; JSON has the audio as base64.
/// </summary>
internal sealed record WebhookBody(PebblePayload Payload, string MessageId, IFormFile? Audio, bool IsButtonEvent = false)
{
    public static bool IsSupported(HttpRequest request) => request.HasFormContentType || request.HasJsonContentType();

    /// <summary>Throws when the body can't be read as the type it claims to be.</summary>
    public static async Task<WebhookBody> ReadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType())
        {
            var form = await request.ReadFormAsync(ct);
            return Create(request, name => form[name].ToString(), form.Files["audio"]);
        }

        using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("expected a JSON object");

        string Field(string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind is not JsonValueKind.Null ? value.ToString() : "";

        IFormFile? audio = null;
        if (Field("audio") is { Length: > 0 } base64)
        {
            var bytes = Convert.FromBase64String(base64);
            var fileName = Field("filename") is { Length: > 0 } sent ? sent : "recording.m4a";
            audio = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "audio", fileName);
        }

        // Click gestures post {"event":"button", …}, always as JSON, with nothing spoken in them.
        return Create(request, Field, audio) with { IsButtonEvent = Field("event") == "button" };
    }

    private static WebhookBody Create(HttpRequest request, Func<string, string> field, IFormFile? audio)
    {
        var latitude = Coordinate(field("latitude"), 90);
        var longitude = Coordinate(field("longitude"), 180);
        var hasLocation = latitude is not null && longitude is not null;

        return new WebhookBody(new PebblePayload
        {
            Transcription = field("transcription"),
            RecordedAtMs = long.TryParse(field("recordedAt"), out var ms) ? ms : null,
            Client = field("client"),
            HasAudio = audio is not null,
            AudioSizeBytes = long.TryParse(request.Headers["X-Audio-Size"].ToString(), out var size) ? size : audio?.Length,
            Latitude = hasLocation ? latitude : null,
            Longitude = hasLocation ? longitude : null,
        }, ReadMessageId(request, field), audio);
    }

    /// <summary>Pebble sends the same X-Index-Delivery on every attempt at a note. Other senders can
    /// use an "id" field instead.</summary>
    private static string ReadMessageId(HttpRequest request, Func<string, string> field) =>
        request.Headers["X-Index-Delivery"].ToString().Trim() is { Length: > 0 } delivery ? delivery : field("id").Trim();

    /// <summary>Null when missing or out of range, so a bad location never costs the note itself.</summary>
    private static double? Coordinate(string text, double limit) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && Math.Abs(value) <= limit
            ? value : null;
}
