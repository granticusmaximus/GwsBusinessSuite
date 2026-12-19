using System.Net;
using System.Net.Http.Json;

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

    // Sign in with Touch ID (back 18-12-26): the address that signs the web view in, opened IN the
    // web view so the session cookie lands in its own store. The server's one-time challenge,
    // signed after Touch ID (TouchIdKeyStore.SignAsync always asks for the fingerprint, or reuses
    // one given to unlock this Mac in the last 5 minutes).
    public async Task<(string? Url, string? Error)> PrepareTouchIdWebSignInAsync(TouchIdKeyStore store, string? returnUrl = null, CancellationToken cancellationToken = default)
    {
        if (store.Info is not { ServerKeyId: var keyId } || keyId == Guid.Empty) return (null, "Touch ID isn't set up on this Mac.");
        try
        {
            var baseUri = new Uri(AppEndpoints.BaseUrl);
            using var challengeResponse = await httpClient.PostAsJsonAsync(new Uri(baseUri, "/auth/touchid/challenge"), new { keyId }, cancellationToken);
            if (!challengeResponse.IsSuccessStatusCode) return (null, "The server didn't answer.");
            using var challengeJson = System.Text.Json.JsonDocument.Parse(await challengeResponse.Content.ReadAsStringAsync(cancellationToken));
            var challenge = Convert.FromBase64String(challengeJson.RootElement.GetProperty("challenge").GetString() ?? string.Empty);
            var (signature, error) = await store.SignAsync(challenge, $"Sign in to GWS Business Suite{(store.Info.Username is { } name ? $" as {name}" : string.Empty)}");
            if (signature is null) return (null, error);
            var path = $"/auth/touchid/web-login?keyId={keyId}&signature={Uri.EscapeDataString(Convert.ToBase64String(signature))}";
            if (!string.IsNullOrWhiteSpace(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal))
                path += $"&returnUrl={Uri.EscapeDataString(returnUrl)}";
            return (new Uri(baseUri, path).AbsoluteUri, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return (null, $"Could not reach the server: {ex.Message}");
        }
    }
}
