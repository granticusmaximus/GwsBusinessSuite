namespace GwsBusinessSuite.Application.Overwatch;

// One Overpass query across several public servers (04-12-26). overpass-api.de answered 502 and
// timed out for Overwatch's mapped CCTV that evening, and some mirrors answer 200 with an HTML
// "runtime error" page (a broken database), so a server counts only when it returns JSON. The last
// server that worked is tried first next time. Key-less, public OpenStreetMap data (ODbL).
public static class OverpassClient
{
    public static readonly string[] Endpoints =
    [
        "https://overpass-api.de/api/interpreter",
        "https://maps.mail.ru/osm/tools/overpass/api/interpreter",
        "https://overpass.kumi.systems/api/interpreter",
        "https://overpass.private.coffee/api/interpreter",
    ];

    private static int _preferred;

    // The JSON answer, or null when no server gave one in time. perServer bounds each attempt.
    public static async Task<string?> QueryAsync(HttpClient http, string query, TimeSpan perServer, CancellationToken cancellationToken)
    {
        var start = Volatile.Read(ref _preferred);
        for (var i = 0; i < Endpoints.Length; i++)
        {
            var index = (start + i) % Endpoints.Length;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(perServer);
            try
            {
                using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("data", query)]);
                using var response = await http.PostAsync(Endpoints[index], content, attempt.Token);
                if (!response.IsSuccessStatusCode) continue;
                var body = await response.Content.ReadAsStringAsync(attempt.Token);
                if (!IsJson(body) || ReportsError(body)) continue;
                Volatile.Write(ref _preferred, index);
                return body;
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Next server.
            }
        }
        return null;
    }

    // Overpass answers a timeout or memory limit as JSON with no elements and a "remark" naming the
    // error ("runtime error: Query timed out ..."); that's a failure, not an empty area.
    public static bool ReportsError(string body)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("remark", out var remark) && remark.ValueKind == System.Text.Json.JsonValueKind.String
                && remark.GetString() is { } text && text.Contains("error", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    public static bool IsJson(string body)
    {
        foreach (var c in body)
        {
            if (char.IsWhiteSpace(c)) continue;
            return c == '{';
        }
        return false;
    }
}
