using System.Text.Json;

namespace PoRepoLineTracker.Client.Services;

/// <summary>
/// Shared RFC 7807 ProblemDetails response parser using trim-safe JsonDocument parsing (Rule 14).
/// </summary>
internal static class ProblemDetailsParser
{
    public static async Task<string?> TryExtractDetailAsync(HttpResponseMessage response, CancellationToken ct = default)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            // ValidationProblemDetails puts field-level messages under "errors"; prefer the first
            // specific reason over the generic validation title.
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in errors.EnumerateObject())
                {
                    if (field.Value.ValueKind != JsonValueKind.Array) continue;
                    foreach (var message in field.Value.EnumerateArray())
                        if (message.GetString() is { Length: > 0 } text) return text;
                }
            }

            if (doc.RootElement.TryGetProperty("detail", out var detail) && !string.IsNullOrWhiteSpace(detail.GetString()))
            {
                return detail.GetString();
            }

            if (doc.RootElement.TryGetProperty("title", out var title) && !string.IsNullOrWhiteSpace(title.GetString()))
            {
                return title.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON payload; fall through to raw body below.
        }

        return body;
    }
}
