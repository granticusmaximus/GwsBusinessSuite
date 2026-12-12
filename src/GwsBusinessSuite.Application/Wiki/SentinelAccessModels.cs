namespace GwsBusinessSuite.Application.Wiki;

// Username is the grant's principal: a username, or SentinelPrincipals.Department(id) for a
// whole-department grant. DisplayLabel is a human-readable name for it.
public sealed record SentinelPermissionView(Guid Id, string Username, string AccessLevel, string? DisplayLabel = null)
{
    public bool IsDepartment => SentinelPrincipals.IsDepartment(Username);
}

// A permission row's principal is a username or "dept:{id}" - every member of that department
// (primary or additional membership) gets the grant. When a person matches several grants on
// the same item, the highest access level wins.
public static class SentinelPrincipals
{
    public const string DepartmentPrefix = "dept:";

    public static string Department(Guid departmentId) => DepartmentPrefix + departmentId.ToString("N");

    public static bool IsDepartment(string principal) => principal.StartsWith(DepartmentPrefix, StringComparison.Ordinal);

    public static Guid? DepartmentId(string principal) =>
        IsDepartment(principal) && Guid.TryParse(principal[DepartmentPrefix.Length..], out var id) ? id : null;
}

public sealed record SentinelShareView(
    Guid Id,
    Guid TargetId,
    bool IsDatabase,
    string? PublicToken,
    DateTimeOffset? ExpiresAt,
    bool AllowSearchIndexing,
    bool IsRevoked,
    bool RequiresPassword = false,
    int ViewCount = 0,
    DateTimeOffset? LastAccessedAt = null,
    bool IsAutomationWorkflow = false,
    bool IncludeSubpages = false,
    string? SiteTitle = null,
    Guid? FormViewId = null,
    bool IsRoadmap = false);

public sealed record SentinelAccessSnapshot(
    IReadOnlyList<SentinelPermissionView> Permissions,
    IReadOnlyList<SentinelShareView> Shares);

// Value object used by batch authorization checks. Page and database IDs are normally globally
// unique, but IsDatabase remains part of the identity because permissions are scoped by both
// columns and callers commonly combine both resource kinds in one workspace tree/search result.
public readonly record struct SentinelAccessTarget(Guid TargetId, bool IsDatabase);

public interface ISentinelAccessService
{
    Task<SentinelAccessSnapshot> GetAccessAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default);
    // D-09 (03-12-26): who can open this besides its own shares - its owner, the workspace it's in,
    // and shares on pages above it (nearest first), for the Share panel to explain.
    Task<SentinelAccessExplanation> ExplainAccessAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default);
    Task SetPermissionAsync(Guid targetId, bool isDatabase, string username, string accessLevel, string performedBy, CancellationToken cancellationToken = default);
    Task RemovePermissionAsync(Guid permissionId, string performedBy, CancellationToken cancellationToken = default);
    Task<SentinelShareView> CreatePublicShareAsync(
        Guid targetId, bool isDatabase, DateTimeOffset? expiresAt, bool allowSearchIndexing, string? password, string performedBy,
        bool isAutomationWorkflow = false, CancellationToken cancellationToken = default,
        bool includeSubpages = false, string? siteTitle = null, Guid? formViewId = null, bool isRoadmap = false);
    Task RevokePublicShareAsync(Guid shareId, string performedBy, CancellationToken cancellationToken = default);
    Task<SentinelShareView?> ResolvePublicShareAsync(string token, CancellationToken cancellationToken = default);
    // Separate from ResolvePublicShareAsync so a caller can show/gate a password prompt
    // before deciding whether the visitor may see the share's target content at all.
    Task<bool> VerifySharePasswordAsync(Guid shareId, string password, CancellationToken cancellationToken = default);
    // Called once the visitor actually sees the target content (after any password gate
    // clears) - separate from ResolvePublicShareAsync so a metadata check or a failed
    // password attempt is never counted as a view.
    Task RecordShareViewAsync(Guid shareId, CancellationToken cancellationToken = default);
    Task<bool> CanAccessAsync(Guid targetId, bool isDatabase, string username, string requiredAccessLevel, CancellationToken cancellationToken = default);
    // Who owns a page or database (private Sentinel, 12-11-26): its creator, or the Sentinel system
    // owner for anything the app or a sync made. Null when the target doesn't exist.
    Task<string?> GetOwnerAsync(Guid targetId, bool isDatabase, CancellationToken cancellationToken = default);
    // Grant (12-12-26): only the owner says who else may see a page, database or board. True when
    // this person owns it, and for a target that isn't a Sentinel page or database (an automation).
    Task<bool> MaySetSharingAsync(Guid targetId, bool isDatabase, string username, CancellationToken cancellationToken = default);
    // A file in Sentinel (/admin/sentinel/files/{id}) belongs to no page of its own: the person who
    // uploaded it can open it, and so can anyone who can view a page or database that links it.
    Task<bool> CanViewFileAsync(Guid fileId, string username, CancellationToken cancellationToken = default);
    // For targets outside the Sentinel page/database hierarchy CanAccessAsync/GetAccessibleTargetsAsync
    // otherwise assume (automation workflows, Part 4.9) - checks only a direct permission row (no
    // ancestor inheritance, since these targets have no parent/child tree) plus the same Admin
    // bypass. Deliberately a separate method rather than teaching CanAccessAsync to fall back to a
    // flat check: CanAccess_ShouldFailClosedForCyclicOrMissingAncestorChains already asserts a
    // direct grant on a target absent from the page/database tables must be denied (a dangling
    // reference, not a different resource kind) - conflating the two would silently break that
    // invariant for real Sentinel targets.
    Task<bool> HasDirectPermissionAsync(Guid targetId, bool isDatabase, string username, string requiredAccessLevel, CancellationToken cancellationToken = default);
    // Automations someone may see or change (12-12-26): the ones they made and the ones its maker invited them to.
    Task<IReadOnlySet<Guid>> GetAccessibleWorkflowsAsync(IReadOnlyCollection<Guid> workflowIds, string username, string requiredAccessLevel, CancellationToken cancellationToken = default);
    // Sharing with a department invites each person in it now, by name; returns who was invited.
    Task<IReadOnlyList<string>> InviteDepartmentAsync(Guid targetId, bool isDatabase, Guid departmentId, string accessLevel, string performedBy, CancellationToken cancellationToken = default);
    // Resolves a complete target set in one graph/permission load so tree and search callers do
    // not issue one authorization query per item. A direct target permission wins; otherwise the
    // nearest page-ancestor permission is inherited. Broken/cyclic ancestry fails closed.
    Task<IReadOnlySet<SentinelAccessTarget>> GetAccessibleTargetsAsync(
        IReadOnlyCollection<SentinelAccessTarget> targets,
        string username,
        string requiredAccessLevel,
        CancellationToken cancellationToken = default);
}

public sealed record SentinelInheritedShare(Guid PageId, string PageTitle, IReadOnlyList<SentinelPermissionView> Permissions);

public sealed record SentinelAccessExplanation(string? Owner, string? WorkspaceName, bool WorkspaceIsPersonal, IReadOnlyList<SentinelInheritedShare> Inherited);
