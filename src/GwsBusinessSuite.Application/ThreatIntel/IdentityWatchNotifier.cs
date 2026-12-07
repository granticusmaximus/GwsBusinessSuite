namespace GwsBusinessSuite.Application.ThreatIntel;

// Something new the identity watch found in the background (06-12-26), for Web Push. Raised for unread
// finds only (a check someone ran shows its results on screen), at most a few per check.
public sealed class IdentityWatchNotifier
{
    public event Action<string, IdentityHitView>? OnHit;

    public void Raise(string username, IdentityHitView hit)
    {
        try { OnHit?.Invoke(username, hit); }
        catch (Exception) { /* a failing listener mustn't stop the watch */ }
    }
}
