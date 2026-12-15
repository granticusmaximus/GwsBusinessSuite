namespace GwsBusinessSuite.App;

// Windows Hello unlock helper for the Windows desktop app (15-12-26).
// Mirrors the Mac app's Touch ID prompt for locked Sentinel pages and sensitive workspace actions,
// using Windows.Security.Credentials.UI.UserConsentVerifier on Windows 10/11 and degrading cleanly
// on non-Windows hosts so shared unit tests can exercise policy/status formatting.

public enum WindowsHelloAvailability
{
    Available,
    DeviceNotPresent,
    NotConfiguredForUser,
    DisabledByPolicy,
    UnsupportedPlatform
}

public sealed record WindowsHelloVerificationResult(
    bool Verified,
    WindowsHelloAvailability Availability,
    string Message);

internal static class WindowsHelloUnlock
{
    public static string FormatAvailabilityMessage(WindowsHelloAvailability availability) => availability switch
    {
        WindowsHelloAvailability.Available => "Windows Hello is ready on this PC.",
        WindowsHelloAvailability.DeviceNotPresent => "No Windows Hello biometric or PIN hardware was detected on this PC.",
        WindowsHelloAvailability.NotConfiguredForUser => "Windows Hello isn't set up for your Windows account yet. Set up a PIN or fingerprint in Windows Settings.",
        WindowsHelloAvailability.DisabledByPolicy => "Windows Hello is disabled by your organization's Windows policy.",
        _ => "Windows Hello is only available on Windows 10/11 devices."
    };

    public static string SanitizePromptReason(string? reason)
    {
        var trimmed = (reason ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "Verify your identity to unlock GWS Business Suite.";
        return trimmed.Length <= 140 ? trimmed : trimmed[..140];
    }

    public static async Task<WindowsHelloAvailability> CheckAvailabilityAsync()
    {
#if WINDOWS
        var availability = await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
        return availability switch
        {
            Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available => WindowsHelloAvailability.Available,
            Windows.Security.Credentials.UI.UserConsentVerifierAvailability.DeviceNotPresent => WindowsHelloAvailability.DeviceNotPresent,
            Windows.Security.Credentials.UI.UserConsentVerifierAvailability.NotConfiguredForUser => WindowsHelloAvailability.NotConfiguredForUser,
            Windows.Security.Credentials.UI.UserConsentVerifierAvailability.DisabledByPolicy => WindowsHelloAvailability.DisabledByPolicy,
            _ => WindowsHelloAvailability.DeviceNotPresent
        };
#else
        await Task.CompletedTask;
        return WindowsHelloAvailability.UnsupportedPlatform;
#endif
    }

    public static async Task<WindowsHelloVerificationResult> RequestVerificationAsync(string? reason)
    {
        var prompt = SanitizePromptReason(reason);
        var availability = await CheckAvailabilityAsync();
        if (availability != WindowsHelloAvailability.Available)
        {
            return new WindowsHelloVerificationResult(false, availability, FormatAvailabilityMessage(availability));
        }

#if WINDOWS
        var outcome = await Windows.Security.Credentials.UI.UserConsentVerifier.RequestVerificationAsync(prompt);
        return outcome switch
        {
            Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified =>
                new WindowsHelloVerificationResult(true, availability, "Verified with Windows Hello."),
            Windows.Security.Credentials.UI.UserConsentVerificationResult.Canceled =>
                new WindowsHelloVerificationResult(false, availability, "Windows Hello verification was cancelled."),
            Windows.Security.Credentials.UI.UserConsentVerificationResult.RetriesExhausted =>
                new WindowsHelloVerificationResult(false, availability, "Too many failed Windows Hello attempts."),
            _ => new WindowsHelloVerificationResult(false, availability, "Windows Hello verification could not be completed.")
        };
#else
        return new WindowsHelloVerificationResult(false, availability, $"{FormatAvailabilityMessage(availability)} ({prompt})");
#endif
    }
}
