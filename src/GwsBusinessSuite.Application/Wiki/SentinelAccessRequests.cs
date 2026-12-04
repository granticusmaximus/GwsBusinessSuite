namespace GwsBusinessSuite.Application.Wiki;

// F-295 request access (03-12-26).
public sealed record SentinelAccessRequestView(Guid Id, Guid TargetId, bool IsDatabase, string TargetTitle, string Requester, string? Message, DateTimeOffset CreatedAt)
{
    public string Url => IsDatabase ? $"/admin/sentinel?database={TargetId}" : $"/admin/sentinel?page={TargetId}";
}

public interface ISentinelAccessRequestService
{
    // Asks for access; returns false when the person can already open it or has already asked.
    Task<bool> RequestAsync(Guid targetId, bool isDatabase, string requester, string? message, CancellationToken cancellationToken = default);
    // Pending requests on everything this person manages the sharing of (Full access).
    Task<IReadOnlyList<SentinelAccessRequestView>> ListForManagerAsync(string username, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SentinelAccessRequestView>> ListForTargetAsync(Guid targetId, bool isDatabase, string username, CancellationToken cancellationToken = default);
    // Grants the level asked for; the approver needs Full access. A requester outside the
    // item's workspace joins it only when the approver owns that workspace (E-001).
    Task ApproveAsync(Guid requestId, string accessLevel, string performedBy, CancellationToken cancellationToken = default);
    Task DeclineAsync(Guid requestId, string performedBy, CancellationToken cancellationToken = default);
}

// Raised for each person who manages a target when someone asks for it, so their bell shows it.
public sealed class SentinelAccessRequestNotifier
{
    public event Action<string>? Requested;
    public void Notify(string manager) => Requested?.Invoke(manager);
}
