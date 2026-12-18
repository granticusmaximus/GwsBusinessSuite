namespace GwsBusinessSuite.Web.Security;

// Who may sign in with Touch ID / Face ID instead of a password (18-12-26, Grant: "for now, only open
// this up to my account"). That's the app's owner (AppOwner: Sentinel:SystemOwner, else the
// longest-standing active Admin). Everyone else keeps password (+ 2FA); so does the owner, as the
// fallback. Widening this later is the one place to change.
public static class BiometricSignIn
{
    public const string Refused = "Touch ID / Face ID sign-in didn't work - use your password instead.";

    public static bool IsAllowed(string? username, string? owner) =>
        !string.IsNullOrWhiteSpace(username)
        && !string.IsNullOrWhiteSpace(owner)
        && string.Equals(username.Trim(), owner.Trim(), StringComparison.OrdinalIgnoreCase);
}
