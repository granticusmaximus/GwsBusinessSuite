using FluentAssertions;
using GwsBusinessSuite.Application.Users;

namespace GwsBusinessSuite.Tests;

public sealed class PasswordPolicyTests
{
    [Theory]
    [InlineData("")]
    [InlineData("short1")]
    [InlineData("seven7!")]
    public void IsWeak_ForAPasswordShorterThanTheMinimumLength_ShouldBeWeak(string password)
    {
        PasswordPolicy.IsWeak(password, "someone", out var reason).Should().BeTrue();
        reason.Should().Contain($"at least {PasswordPolicy.MinLength} characters");
    }

    [Fact]
    public void IsWeak_WhenThePasswordMatchesTheUsername_ShouldBeWeakRegardlessOfCase()
    {
        PasswordPolicy.IsWeak("GrantWatson12", "grantwatson12", out var reason).Should().BeTrue();
        reason.Should().Contain("username");
    }

    [Theory]
    [InlineData("password")]
    [InlineData("12345678")]
    [InlineData("administrator")]
    [InlineData("ADMINISTRATOR")]
    [InlineData("Administrator")]
    public void IsWeak_ForACommonlyGuessedPasswordThatMeetsTheLengthMinimum_ShouldBeWeakRegardlessOfCase(string password)
    {
        PasswordPolicy.IsWeak(password, "someone", out var reason).Should().BeTrue();
        reason.Should().Contain("commonly guessed");
    }

    [Fact]
    public void IsWeak_ForALongUniquePassword_ShouldNotBeWeak()
    {
        PasswordPolicy.IsWeak("Tr0ub4dor&CorrectHorse", "someone", out var reason).Should().BeFalse();
        reason.Should().BeEmpty();
    }

    [Fact]
    public void IsWeak_ForAUniqueEightCharacterPassword_ShouldNotBeWeak()
    {
        PasswordPolicy.IsWeak("N3wPass!", "someone", out var reason).Should().BeFalse();
        reason.Should().BeEmpty();
    }

    [Fact]
    public void IsWeak_WhenUsernameIsNullOrWhitespace_ShouldSkipTheUsernameCheck()
    {
        PasswordPolicy.IsWeak("Tr0ub4dor&CorrectHorse", null, out _).Should().BeFalse();
        PasswordPolicy.IsWeak("Tr0ub4dor&CorrectHorse", "   ", out _).Should().BeFalse();
    }

    [Fact]
    public void IsWeak_ChecksLengthBeforeTheUsernameMatch_SoAShortUsernameMatchIsReportedAsTooShort()
    {
        // "ab" both matches the username AND is under MinLength - the length check runs
        // first, so the reason should reflect that, not the username-match branch.
        PasswordPolicy.IsWeak("ab", "ab", out var reason).Should().BeTrue();
        reason.Should().Contain("at least");
    }
}
