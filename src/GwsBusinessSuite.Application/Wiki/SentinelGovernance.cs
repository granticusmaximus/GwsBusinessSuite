using System.Text.Json;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// Batch 6 Sentinel Governance & Enterprise Security (15-12-26):
// F-181 Export restrictions, F-182 Public sharing restrictions,
// F-183 Workspace creation controls, F-364 MFA enforcement,
// F-369 Content ownership transfer, F-370 Two-step verification.

public sealed record SentinelGovernancePolicy(
    bool RestrictExportsToOwnerOrAdmin = false,
    bool DisablePublicSharing = false,
    bool RestrictWorkspaceCreationToAdmins = false,
    bool RequireMfaForAdmins = false,
    bool RequireMfaForAllUsers = false,
    IReadOnlyList<string>? AllowedExportFormats = null)
{
    public static SentinelGovernancePolicy Default { get; } = new();
}

public sealed record SentinelGovernanceDecision(bool Allowed, string? Reason = null)
{
    public static SentinelGovernanceDecision Allow { get; } = new(true);
    public static SentinelGovernanceDecision Deny(string reason) => new(false, reason);
}

public sealed record SentinelMfaEvaluation(
    bool MfaRequiredForSignIn,
    bool EnrollmentRequired,
    string? Notice = null);

public static class SentinelGovernancePolicyJson
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static SentinelGovernancePolicy Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return SentinelGovernancePolicy.Default;
        try
        {
            return JsonSerializer.Deserialize<SentinelGovernancePolicy>(json, JsonOptions) ?? SentinelGovernancePolicy.Default;
        }
        catch (JsonException)
        {
            return SentinelGovernancePolicy.Default;
        }
    }

    public static string Serialize(SentinelGovernancePolicy policy) =>
        JsonSerializer.Serialize(policy, JsonOptions);
}

public static class SentinelGovernanceRules
{
    // F-181: export restrictions by role, ownership, and allowed export format.
    public static SentinelGovernanceDecision CanExport(
        SentinelGovernancePolicy policy,
        string? role,
        bool isOwner,
        string format)
    {
        var normalizedFormat = (format ?? string.Empty).Trim().ToLowerInvariant();
        if (policy.AllowedExportFormats is { Count: > 0 } allowed
            && !allowed.Any(item => string.Equals(item?.Trim(), normalizedFormat, StringComparison.OrdinalIgnoreCase)))
        {
            return SentinelGovernanceDecision.Deny($"Exporting as '{normalizedFormat}' is disabled by workspace governance policy.");
        }

        if (policy.RestrictExportsToOwnerOrAdmin && !isOwner && !IsAdmin(role))
        {
            return SentinelGovernanceDecision.Deny("Only page owners or administrators can export content under the current governance policy.");
        }

        return SentinelGovernanceDecision.Allow;
    }

    // F-182: public sharing restrictions (owner-only rule remains intact; policy can additionally disable public links).
    public static SentinelGovernanceDecision CanCreatePublicShare(
        SentinelGovernancePolicy policy,
        string? role,
        bool isOwner)
    {
        if (!isOwner)
        {
            return SentinelGovernanceDecision.Deny("Only the content owner may publish or share public links.");
        }

        if (policy.DisablePublicSharing)
        {
            return SentinelGovernanceDecision.Deny("Public link sharing is disabled by workspace governance policy.");
        }

        return SentinelGovernanceDecision.Allow;
    }

    // F-183: workspace creation controls.
    public static SentinelGovernanceDecision CanCreateWorkspace(
        SentinelGovernancePolicy policy,
        string? role)
    {
        if (policy.RestrictWorkspaceCreationToAdmins && !IsAdmin(role))
        {
            return SentinelGovernanceDecision.Deny("Creating new workspaces is restricted to administrators.");
        }

        return SentinelGovernanceDecision.Allow;
    }

    // F-364 / F-370: opt-in two-step verification + optional MFA enforcement policy.
    public static SentinelMfaEvaluation EvaluateMfa(
        SentinelGovernancePolicy policy,
        string? role,
        bool mfaEnabled)
    {
        if (mfaEnabled)
        {
            return new SentinelMfaEvaluation(
                MfaRequiredForSignIn: true,
                EnrollmentRequired: false,
                Notice: "Two-step verification is active on this account.");
        }

        var enforced = policy.RequireMfaForAllUsers || (policy.RequireMfaForAdmins && IsAdmin(role));
        if (enforced)
        {
            return new SentinelMfaEvaluation(
                MfaRequiredForSignIn: false,
                EnrollmentRequired: true,
                Notice: "Workspace security policy requires enrolling an authenticator app (two-step verification).");
        }

        return new SentinelMfaEvaluation(MfaRequiredForSignIn: false, EnrollmentRequired: false);
    }

    private static bool IsAdmin(string? role) =>
        string.Equals(role?.Trim(), AppRoles.Admin, StringComparison.OrdinalIgnoreCase);
}

// F-369: AppOwner-only content ownership transfer (offboarding / account handoff).
public sealed record SentinelOwnershipTransferResult(
    string FromUsername,
    string ToUsername,
    int PagesTransferred,
    int DatabasesTransferred,
    int WorkspacesTransferred,
    int WorkflowsTransferred,
    DateTimeOffset TransferredAt);

public interface ISentinelOwnershipTransferService
{
    Task<SentinelOwnershipTransferResult> TransferAllAsync(
        string fromUsername,
        string toUsername,
        string performedBy,
        CancellationToken cancellationToken = default);
}
