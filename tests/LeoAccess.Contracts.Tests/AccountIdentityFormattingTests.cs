using LeoAccess.Contracts.Authentication;
using Xunit;

namespace LeoAccess.Contracts.Tests;

public sealed class AccountIdentityFormattingTests
{
    [Theory]
    [InlineData("alex.morgan", "ALEX.MORGAN")]
    [InlineData("  mixed.Case  ", "MIXED.CASE")]
    [InlineData("", "")]
    public void DisplayUsername_UppercasesWithoutChangingCanonicalIdentity(string input, string expected)
    {
        Assert.Equal(expected, AccountIdentity.DisplayUsername(input));
    }

    [Theory]
    [InlineData("alex@example.com", "Alex@example.com")]
    [InlineData("ALICE@EXAMPLE.COM", "ALICE@EXAMPLE.COM")]
    [InlineData("", "")]
    public void DisplayEmail_CapitalisesOnlyTheFirstDisplayedCharacter(string input, string expected)
    {
        Assert.Equal(expected, AccountIdentity.DisplayEmail(input));
    }
}
