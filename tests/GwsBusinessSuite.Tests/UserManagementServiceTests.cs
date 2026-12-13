using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Users;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace GwsBusinessSuite.Tests;

public sealed class UserManagementServiceTests
{
    [Fact]
    public async Task CreateUserAsync_ShouldSucceed_ForValidInput()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        var result = await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith",
            Password = "correct-horse",
            Role = AppRoles.Author
        });

        result.Succeeded.Should().BeTrue();
        var users = await service.ListUsersAsync();
        users.Should().ContainSingle(u => u.Username == "jsmith" && u.Role == AppRoles.Author);
        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync(u => u.Username == "jsmith")).CreatedBy.Should().Be("grantwatson");
    }

    [Fact]
    public async Task CreateUserAsync_ShouldFail_ForDuplicateUsername()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse", Role = AppRoles.Author });

        var result = await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "another-password", Role = AppRoles.Author });

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("already taken");
        (await service.ListUsersAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task CreateUserAsync_ShouldFail_ForPasswordShorterThanTwelveCharacters()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        var result = await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith",
            Password = "short1",
            Role = AppRoles.Author
        });

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("12 characters");
        (await service.ListUsersAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task CreateUserAsync_ShouldFail_WhenPasswordMatchesUsername()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        var result = await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmithjsmith",
            Password = "jsmithjsmith",
            Role = AppRoles.Author
        });

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("same as the username");
    }

    [Fact]
    public async Task CreateUserAsync_ShouldFail_ForACommonlyGuessedPassword()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        // "administrator" (13 chars) clears the length check on its own, so this
        // specifically exercises the common-password blocklist rather than length.
        var result = await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith",
            Password = "administrator",
            Role = AppRoles.Author
        });

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("commonly guessed");
    }

    [Fact]
    public async Task CreateUserAsync_ShouldFail_ForInvalidRole()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        var result = await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith",
            Password = "correct-horse",
            Role = "SuperUser"
        });

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("Invalid role");
    }

    [Fact]
    public async Task ChangeRoleAsync_ShouldUpdateRole_ForAValidWhitelistedRole()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "author1", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ChangeRoleAsync(userId, AppRoles.Contributor);

        result.Succeeded.Should().BeTrue();
        (await service.ListUsersAsync()).Single().Role.Should().Be(AppRoles.Contributor);
        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync(u => u.Id == userId)).UpdatedBy.Should().Be("grantwatson");
    }

    [Fact]
    public async Task ChangeRoleAsync_ShouldFail_ForABogusRole()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "author1", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ChangeRoleAsync(userId, "SuperUser");

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("Invalid role");
    }

    [Fact]
    public async Task ResetPasswordAsync_ShouldSucceed_ForValidPassword()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ResetPasswordAsync(userId, "new-correct-horse");

        result.Succeeded.Should().BeTrue();
        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync(u => u.Id == userId)).UpdatedBy.Should().Be("grantwatson");
    }

    [Fact]
    public async Task ResetPasswordAsync_ShouldFail_ForPasswordShorterThanTwelveCharacters()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ResetPasswordAsync(userId, "short1");

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("12 characters");
    }

    [Fact]
    public async Task ResetPasswordAsync_ShouldFail_WhenNewPasswordMatchesTheUsername()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmithjsmith", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ResetPasswordAsync(userId, "jsmithjsmith");

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("same as the username");
    }

    [Fact]
    public async Task ToggleActiveAsync_ShouldFlipActiveState_ForANonAdminOrNonLastAdminUser()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "author1", Password = "correct-horse", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var deactivateResult = await service.ToggleActiveAsync(userId);
        deactivateResult.Succeeded.Should().BeTrue();
        (await service.ListUsersAsync()).Single().IsActive.Should().BeFalse();
        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync(u => u.Id == userId)).UpdatedBy.Should().Be("grantwatson");

        var reactivateResult = await service.ToggleActiveAsync(userId);
        reactivateResult.Succeeded.Should().BeTrue();
        (await service.ListUsersAsync()).Single().IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task ToggleActiveAsync_ShouldReject_DeactivatingTheSoleRemainingAdmin()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        // The signed-in owner (grantwatson) is the only Admin: turning themself off is refused.
        await service.CreateUserAsync(new CreateUserInput { Username = "grantwatson", Password = "correct-horse", Role = AppRoles.Admin });
        var adminId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ToggleActiveAsync(adminId);

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("your own account");
        (await service.ListUsersAsync()).Single().IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task ChangeRoleAsync_ShouldReject_DemotingTheSoleRemainingAdmin()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "grantwatson", Password = "correct-horse", Role = AppRoles.Admin });
        var adminId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ChangeRoleAsync(adminId, AppRoles.Author);

        result.Succeeded.Should().BeFalse();
        result.FailureReason.Should().Contain("last Admin");
        (await service.ListUsersAsync()).Single().Role.Should().Be(AppRoles.Admin);
    }

    [Fact]
    public async Task ToggleActiveAsync_ShouldAllowDeactivatingAnAdmin_WhenAnotherActiveAdminExists()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "grantwatson", Password = "correct-horse", Role = AppRoles.Admin });
        await service.CreateUserAsync(new CreateUserInput { Username = "admin2", Password = "correct-horse", Role = AppRoles.Admin });
        var firstAdminId = (await service.ListUsersAsync()).First(u => u.Username == "admin2").Id;

        var result = await service.ToggleActiveAsync(firstAdminId);

        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task AttemptLoginAsync_ShouldSucceed_ForValidCredentials()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        var result = await service.AttemptLoginAsync("jsmith", "correct-horse-battery");

        result.Succeeded.Should().BeTrue();
        result.IsLockedOut.Should().BeFalse();
        result.User.Should().NotBeNull();
        result.User!.Username.Should().Be("jsmith");
    }

    [Fact]
    public async Task AttemptLoginAsync_ShouldFail_ForNonexistentUsername_WithoutReportingLockout()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);

        var result = await service.AttemptLoginAsync("nobody", "whatever-password");

        result.Succeeded.Should().BeFalse();
        result.IsLockedOut.Should().BeFalse();
        result.User.Should().BeNull();
    }

    [Fact]
    public async Task AttemptLoginAsync_ShouldFail_ForAnInactiveUser()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;
        await service.ToggleActiveAsync(userId);

        var result = await service.AttemptLoginAsync("jsmith", "correct-horse-battery");

        result.Succeeded.Should().BeFalse();
        result.IsLockedOut.Should().BeFalse();
    }

    [Fact]
    public async Task AttemptDeviceLoginAsync_ShouldSucceed_WhenTheSecretAndCredentialsAreBothCorrect()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        var result = await service.AttemptDeviceLoginAsync("real-secret", "real-secret", "jsmith", "correct-horse-battery");

        result.Should().NotBeNull();
        result!.Succeeded.Should().BeTrue();
        result.User!.Username.Should().Be("jsmith");
    }

    [Fact]
    public async Task AttemptDeviceLoginAsync_ShouldReturnNull_ForAWrongSecret_RegardlessOfCredentials()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        var result = await service.AttemptDeviceLoginAsync("wrong-secret", "real-secret", "jsmith", "correct-horse-battery");

        result.Should().BeNull();
        // A wrong secret must never even attempt the password check - no failed-attempt/lockout
        // side effect from a request that never had the right secret in the first place.
        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync()).FailedLoginAttempts.Should().Be(0);
    }

    [Fact]
    public async Task AttemptDeviceLoginAsync_ShouldReturnNull_WhenNoSecretIsConfigured()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        var result = await service.AttemptDeviceLoginAsync("anything", "", "jsmith", "correct-horse-battery");

        result.Should().BeNull("an unset/empty configured secret must always fail closed");
    }

    [Fact]
    public async Task AttemptDeviceLoginAsync_ShouldReturnAFailedResult_ForTheRightSecretButWrongPassword()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        var result = await service.AttemptDeviceLoginAsync("real-secret", "real-secret", "jsmith", "wrong-password");

        result.Should().NotBeNull("the secret was correct, so the normal credential-check result should flow through");
        result!.Succeeded.Should().BeFalse();
        result.User.Should().BeNull();
    }

    [Fact]
    public async Task AttemptDeviceLoginAsync_ShouldStillRespectAccountLockout_WhenTheSecretIsCorrect()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });
        for (var i = 0; i < LoginLockoutPolicy.MaxFailedAttempts; i++)
        {
            await service.AttemptLoginAsync("jsmith", "wrong-password");
        }

        var result = await service.AttemptDeviceLoginAsync("real-secret", "real-secret", "jsmith", "correct-horse-battery");

        result.Should().NotBeNull();
        result!.IsLockedOut.Should().BeTrue();
    }

    [Fact]
    public async Task AttemptLoginAsync_ShouldIncrementFailedAttempts_OnWrongPassword_WithoutLockingOutBeforeTheThreshold()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        for (var i = 0; i < LoginLockoutPolicy.MaxFailedAttempts - 1; i++)
        {
            var attempt = await service.AttemptLoginAsync("jsmith", "wrong-password");
            attempt.Succeeded.Should().BeFalse();
            attempt.IsLockedOut.Should().BeFalse();
        }

        await using var db = CreateReadDbContext(connection);
        (await db.AppUsers.SingleAsync()).FailedLoginAttempts.Should().Be(LoginLockoutPolicy.MaxFailedAttempts - 1);
    }

    [Fact]
    public async Task AttemptLoginAsync_ShouldLockAccount_AfterReachingMaxFailedAttempts_ThenRejectEvenTheCorrectPassword()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });

        LoginAttemptResult lastAttempt = null!;
        for (var i = 0; i < LoginLockoutPolicy.MaxFailedAttempts; i++)
        {
            lastAttempt = await service.AttemptLoginAsync("jsmith", "wrong-password");
        }

        lastAttempt.Succeeded.Should().BeFalse();
        lastAttempt.IsLockedOut.Should().BeTrue();
        lastAttempt.LockoutRemaining.Should().NotBeNull();

        // Even the correct password is rejected while locked out - the lockout check
        // runs before password verification.
        var correctPasswordAttempt = await service.AttemptLoginAsync("jsmith", "correct-horse-battery");
        correctPasswordAttempt.Succeeded.Should().BeFalse();
        correctPasswordAttempt.IsLockedOut.Should().BeTrue();

        await using var db = CreateReadDbContext(connection);
        var user = await db.AppUsers.SingleAsync();
        user.FailedLoginAttempts.Should().Be(0, "the counter resets once a lockout is triggered");
        user.LockoutEndAt.Should().NotBeNull();
    }

    [Fact]
    public async Task UnlockUserAsync_ShouldClearLockoutAndFailedAttempts()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;
        for (var i = 0; i < LoginLockoutPolicy.MaxFailedAttempts; i++)
        {
            await service.AttemptLoginAsync("jsmith", "wrong-password");
        }

        var unlockResult = await service.UnlockUserAsync(userId);
        unlockResult.Succeeded.Should().BeTrue();

        await using var db = CreateReadDbContext(connection);
        var user = await db.AppUsers.SingleAsync(u => u.Id == userId);
        user.LockoutEndAt.Should().BeNull();
        user.FailedLoginAttempts.Should().Be(0);

        var loginAfterUnlock = await service.AttemptLoginAsync("jsmith", "correct-horse-battery");
        loginAfterUnlock.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task ResetPasswordAsync_ShouldAlsoClearAnyExistingLockout()
    {
        using var connection = await OpenConnectionAsync();
        var service = CreateService(connection);
        await service.CreateUserAsync(new CreateUserInput { Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author });
        var userId = (await service.ListUsersAsync()).Single().Id;
        for (var i = 0; i < LoginLockoutPolicy.MaxFailedAttempts; i++)
        {
            await service.AttemptLoginAsync("jsmith", "wrong-password");
        }

        var resetResult = await service.ResetPasswordAsync(userId, "brand-new-password-123");
        resetResult.Succeeded.Should().BeTrue();

        await using var db = CreateReadDbContext(connection);
        var user = await db.AppUsers.SingleAsync(u => u.Id == userId);
        user.LockoutEndAt.Should().BeNull();
        user.FailedLoginAttempts.Should().Be(0);
    }

    [Fact]
    public async Task MfaEnrollmentAndVerification_ShouldRequireFreshTotp_AndConsumeRecoveryCodesOnce()
    {
        using var connection = await OpenConnectionAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 7, 31, 20, 0, 0, TimeSpan.Zero));
        var service = CreateService(connection, new PassthroughSecretProtector(), clock);
        await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith",
            Password = "correct-horse-battery",
            Role = AppRoles.Author
        });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var enrollment = await service.PrepareMfaEnrollmentAsync(userId);
        enrollment.Should().NotBeNull();
        var firstCode = GenerateTotp(enrollment!.Secret, clock.GetUtcNow());
        var completed = await service.CompleteMfaEnrollmentAsync(userId, firstCode);

        completed.Succeeded.Should().BeTrue();
        completed.User!.MfaEnabled.Should().BeTrue();
        completed.RecoveryCodes.Should().HaveCount(10).And.OnlyHaveUniqueItems();

        (await service.VerifyMfaAsync(userId, firstCode)).Succeeded.Should().BeFalse("a TOTP step cannot be replayed");
        clock.Advance(TimeSpan.FromSeconds(30));
        (await service.VerifyMfaAsync(userId, GenerateTotp(enrollment.Secret, clock.GetUtcNow()))).Succeeded.Should().BeTrue();

        var recoveryCode = completed.RecoveryCodes[0];
        var recovery = await service.VerifyMfaAsync(userId, recoveryCode);
        recovery.Succeeded.Should().BeTrue();
        recovery.UsedRecoveryCode.Should().BeTrue();
        (await service.VerifyMfaAsync(userId, recoveryCode)).Succeeded.Should().BeFalse("recovery codes are one-time use");
    }

    [Fact]
    public async Task AccountAdministration_ShouldWriteSecurityAuditEventsWithoutPasswords()
    {
        using var connection = await OpenConnectionAsync();
        var audit = new RecordingSecurityAuditService();
        var service = CreateService(connection, securityAuditService: audit);
        await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author
        });
        var userId = (await service.ListUsersAsync()).Single().Id;
        await service.ChangeRoleAsync(userId, AppRoles.Contributor);
        await service.ResetPasswordAsync(userId, "different-correct-horse-2026");
        await service.ToggleActiveAsync(userId);

        audit.Events.Select(item => item.Action).Should().ContainInOrder(
            "UserCreated", "UserRoleChanged", "PasswordReset", "UserDeactivated");
        var serialized = System.Text.Json.JsonSerializer.Serialize(audit.Events);
        serialized.Should().NotContain("correct-horse-battery").And.NotContain("different-correct-horse-2026");
    }

    [Fact]
    public async Task ChangeRoleAsync_ShouldStillReportSuccess_WhenTheSecurityAuditWriteFails()
    {
        // Regression test: RecordAsync used to run inside the same try/catch as the role-change
        // commit, so an audit-write failure (this fake simulates the SQLite/audit-service
        // failure mode a transient error or the audit service's own write-gate timeout could
        // cause) turned an already-successful role change into a reported Failure, with the
        // caller told nothing happened even though the account was actually promoted.
        using var connection = await OpenConnectionAsync();
        var audit = new ThrowingSecurityAuditService();
        var service = CreateService(connection, securityAuditService: audit);
        await service.CreateUserAsync(new CreateUserInput
        {
            Username = "jsmith", Password = "correct-horse-battery", Role = AppRoles.Author
        });
        var userId = (await service.ListUsersAsync()).Single().Id;

        var result = await service.ChangeRoleAsync(userId, AppRoles.Admin);

        result.Succeeded.Should().BeTrue("the role change itself committed even though the audit write failed");
        (await service.ListUsersAsync()).Single().Role.Should().Be(AppRoles.Admin);
    }

    private static UserManagementService CreateService(
        SqliteConnection connection,
        ISecretProtector? secretProtector = null,
        TimeProvider? timeProvider = null,
        GwsBusinessSuite.Application.SecurityAudit.ISecurityAuditService? securityAuditService = null) =>
        new(
            new TestDbContextFactory(connection),
            new PasswordHasher<AppUser>(),
            NullLogger<UserManagementService>.Instance,
            new FixedCurrentUserAccessor("grantwatson"),
            secretProtector,
            timeProvider,
            securityAuditService);

    private static ApplicationDbContext CreateReadDbContext(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

    private static async Task<SqliteConnection> OpenConnectionAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        return connection;
    }

    // UserManagementService deliberately takes IDbContextFactory (fresh short-lived
    // contexts per operation) rather than a single shared context - this fake mirrors that
    // by handing out a new ApplicationDbContext per call, all sharing one open in-memory
    // SQLite connection so data persists across them.
    private sealed class TestDbContextFactory(SqliteConnection connection) : IDbContextFactory<ApplicationDbContext>
    {
        public ApplicationDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);

        public Task<ApplicationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class PassthroughSecretProtector : ISecretProtector
    {
        public string Protect(string plaintext) => $"protected::{plaintext}";
        public string Unprotect(string protectedValue) => protectedValue["protected::".Length..];
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now = _now.Add(value);
    }

    private sealed class RecordingSecurityAuditService : GwsBusinessSuite.Application.SecurityAudit.ISecurityAuditService
    {
        public List<GwsBusinessSuite.Application.SecurityAudit.SecurityAuditInput> Events { get; } = [];
        public Task<Guid> RecordAsync(GwsBusinessSuite.Application.SecurityAudit.SecurityAuditInput input, CancellationToken cancellationToken = default)
        {
            Events.Add(input);
            return Task.FromResult(Guid.NewGuid());
        }
        public Task<GwsBusinessSuite.Application.SecurityAudit.SecurityAuditPage> QueryAsync(GwsBusinessSuite.Application.SecurityAudit.SecurityAuditQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GwsBusinessSuite.Application.SecurityAudit.SecurityAuditIntegrityResult> VerifyIntegrityAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ThrowingSecurityAuditService : GwsBusinessSuite.Application.SecurityAudit.ISecurityAuditService
    {
        public Task<Guid> RecordAsync(GwsBusinessSuite.Application.SecurityAudit.SecurityAuditInput input, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated audit write failure.");
        public Task<GwsBusinessSuite.Application.SecurityAudit.SecurityAuditPage> QueryAsync(GwsBusinessSuite.Application.SecurityAudit.SecurityAuditQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GwsBusinessSuite.Application.SecurityAudit.SecurityAuditIntegrityResult> VerifyIntegrityAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static string GenerateTotp(string base32Secret, DateTimeOffset now)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        var buffer = 0;
        var bits = 0;
        foreach (var character in base32Secret)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)((buffer >> (bits - 8)) & 255));
                bits -= 8;
            }
        }

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, now.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(bytes.ToArray(), counter);
        var offset = hash[^1] & 0x0f;
        var value = ((hash[offset] & 0x7f) << 24)
                    | (hash[offset + 1] << 16)
                    | (hash[offset + 2] << 8)
                    | hash[offset + 3];
        return (value % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }
}
