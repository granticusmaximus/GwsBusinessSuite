using System.ComponentModel.DataAnnotations;

namespace GwsBusinessSuite.Application.Users;

public sealed class UserView
{
    public Guid Id { get; init; }
    public string Username { get; init; } = string.Empty;
    public string Role { get; init; } = string.Empty;
    public bool IsActive { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LockoutEndAt { get; init; }
    public bool MfaEnabled { get; init; }
    public string Email { get; init; } = string.Empty;
    // When they last set their password (null: their set-your-password link hasn't been used yet).
    public DateTimeOffset? PasswordSetAt { get; init; }
    public DateTimeOffset? PasswordLinkExpiresAt { get; init; }
}

public sealed record MfaEnrollment(string Secret, string AuthenticatorUri);

public sealed record MfaEnrollmentResult(
    bool Succeeded,
    UserView? User,
    IReadOnlyList<string> RecoveryCodes,
    string? FailureReason = null);

public sealed record MfaVerificationResult(
    bool Succeeded,
    UserView? User,
    bool UsedRecoveryCode = false,
    string? FailureReason = null);

public sealed class CreateUserInput
{
    [Required(ErrorMessage = "Username is required.")]
    public string Username { get; init; } = string.Empty;

    // Where the set-your-password link goes (12-12-26): the owner never chooses or sees a password.
    // Required unless a password is given (UserManagementService checks it).
    public string Email { get; init; } = string.Empty;

    // Optional, for scripts and tests only: an account made from the users page has none until its
    // owner uses the emailed link. When given, PasswordPolicy applies (server-side).
    public string Password { get; init; } = string.Empty;

    public string Role { get; init; } = string.Empty;
}

// A set-your-password link (12-12-26). Link is shown to the owner only when it couldn't be emailed,
// so they can pass it on themselves.
public sealed record AccountLinkResult(bool Succeeded, string? FailureReason = null, bool Emailed = false, string? Link = null);

public sealed record PasswordLinkResult(bool Succeeded, string? FailureReason = null, UserView? User = null, bool FirstTime = false);

public sealed record UserManagementResult(bool Succeeded, string? FailureReason = null, Guid? UserId = null)
{
    public static UserManagementResult Success(Guid? userId = null) => new(true, null, userId);
    public static UserManagementResult Failure(string reason) => new(false, reason);
}
