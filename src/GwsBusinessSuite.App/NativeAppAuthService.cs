using System.Net;

namespace GwsBusinessSuite.App;

// WebSignInUrl: the one-time address that signs the web view in (null from a server too old to issue one).
public sealed record DeviceLoginResult(bool Succeeded, string? ErrorMessage, string? WebSignInUrl);

// Verifies the username and password for a provisioned Mac. A one-time code sets the actual
// session cookie in the WebView's own cookie store.
public sealed class NativeAppAuthService(HttpClient httpClient)
{
    public async Task<DeviceLoginResult> LoginAsync(
        string deviceSecret, string username, string password, CancellationToken cancellationToken = default)
    {
        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["deviceSecret"] = deviceSecret,
            ["username"] = username,
            ["password"] = password,
            ["handoff"] = "1"
        });

        HttpResponseMessage response;
        try
        {
            response = await httpClient.PostAsync(
                new Uri(new Uri(AppEndpoints.BaseUrl), "/auth/device-login"), content, cancellationToken);
        }
        catch (Exception ex)
        {
            return new DeviceLoginResult(false, $"Could not reach the server: {ex.Message}", null);
        }

        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Locked => "This account is temporarily locked out after too many failed attempts.",
                HttpStatusCode.TooManyRequests => "Too many sign-in attempts from this network - wait a few minutes, then try again.",
                _ => "Invalid device secret, username, or password."
            };
            return new DeviceLoginResult(false, message, null);
        }

        string? code = null;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && json.RootElement.TryGetProperty("handoff", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String)
                code = value.GetString();
        }
        catch (System.Text.Json.JsonException)
        {
            // An older server answers with an empty 200 and no code.
        }
        var url = string.IsNullOrEmpty(code) ? null
            : new Uri(new Uri(AppEndpoints.BaseUrl), $"/auth/device-login/web?code={Uri.EscapeDataString(code)}").AbsoluteUri;
        return new DeviceLoginResult(true, null, url);
    }
}
