using FluentAssertions;
using GwsBusinessSuite.Web.Security;

namespace GwsBusinessSuite.Tests;

// Touch ID / Face ID sign-in is the owner's alone for now (18-12-26).
public sealed class BiometricSignInTests
{
    [Theory]
    [InlineData("grantwatson", "grantwatson", true)]
    [InlineData("GrantWatson ", "grantwatson", true)]
    [InlineData("author1", "grantwatson", false)]
    [InlineData("grantwatson", null, false)]
    [InlineData(null, "grantwatson", false)]
    [InlineData("", "", false)]
    public void OnlyTheAppOwnerMaySignInWithABiometricKey(string? username, string? owner, bool allowed) =>
        BiometricSignIn.IsAllowed(username, owner).Should().Be(allowed);
}
