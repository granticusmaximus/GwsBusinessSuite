namespace GwsBusinessSuite.Application.Users;

public interface IUserManagementService
{
    Task<IReadOnlyList<UserView>> ListUsersAsync(CancellationToken cancellationToken = default);

    Task<UserManagementResult> CreateUserAsync(CreateUserInput input, CancellationToken cancellationToken = default);

    // Accounts are the app owner's to run (12-12-26): AppOwner. Everything that changes an account
    // refuses anyone else.
    Task<bool> CanManageAccountsAsync(string username, CancellationToken cancellationToken = default);
    Task<string?> GetAccountOwnerAsync(CancellationToken cancellationToken = default);
    Task<UserManagementResult> SetEmailAsync(Guid userId, string email, CancellationToken cancellationToken = default);
    Task<AccountLinkResult> SendPasswordLinkAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<PasswordLinkResult> SetPasswordWithLinkAsync(string token, string newPassword, CancellationToken cancellationToken = default);
    Task<bool> IsSessionValidAsync(Guid userId, string? stamp, CancellationToken cancellationToken = default);
    Task<string> GetSecurityStampAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<bool> RecordSignInDeviceAsync(Guid userId, string deviceHash, string label, CancellationToken cancellationToken = default);

    Task<UserManagementResult> ChangeRoleAsync(Guid userId, string newRole, CancellationToken cancellationToken = default);

    Task<UserManagementResult> ResetPasswordAsync(Guid userId, string newPassword, CancellationToken cancellationToken = default);

    Task<UserManagementResult> ToggleActiveAsync(Guid userId, CancellationToken cancellationToken = default);

    // Verifies credentials with per-account lockout tracking (see LoginLockoutPolicy) -
    // the sole entry point /auth/login uses, so the endpoint itself never touches
    // AppUser/PasswordHash directly.
    Task<LoginAttemptResult> AttemptLoginAsync(string username, string password, CancellationToken cancellationToken = default);

    // For the native app's device-secret login (/auth/device-login) - lets it skip the
    // interactive MFA challenge against the real server via a pre-provisioned shared secret,
    // never a client-supplied/spoofable signal. Returns null (never even attempting the
    // username/password check, so a bad secret never touches lockout state) when providedSecret
    // doesn't match configuredSecret via a fixed-time comparison, or when either is
    // empty/whitespace (an unconfigured secret always fails closed). A non-null result is
    // AttemptLoginAsync's own result verbatim - same lockout/success semantics, just gated
    // behind the extra secret check.
    Task<LoginAttemptResult?> AttemptDeviceLoginAsync(
        string providedSecret, string configuredSecret, string username, string password,
        CancellationToken cancellationToken = default);

    Task<MfaEnrollment?> PrepareMfaEnrollmentAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<MfaEnrollmentResult> CompleteMfaEnrollmentAsync(Guid userId, string code, CancellationToken cancellationToken = default);

    Task<MfaVerificationResult> VerifyMfaAsync(Guid userId, string code, CancellationToken cancellationToken = default);

    // Admin override to clear a lockout (and reset the failed-attempt counter) without
    // waiting for it to expire, independent of resetting the password.
    Task<UserManagementResult> UnlockUserAsync(Guid userId, CancellationToken cancellationToken = default);
}
