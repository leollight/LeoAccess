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

    [Fact]
    public void DisplayRole_UsesRegularSingularAndUppercaseAdministratorLabels()
    {
        Assert.Equal("REGULAR", AccountIdentity.DisplayRole("User"));
        Assert.Equal("ADMINISTRATOR", AccountIdentity.DisplayRole("Administrator"));
        Assert.Equal("PRIMARY ADMINISTRATOR", AccountIdentity.DisplayRole("Administrator", isPrimaryAdministrator: true));
    }

    [Fact]
    public void AccountCode_IsThreeDigitsAndTwoUppercaseLetters()
    {
        for (var i = 0; i < 100; i++)
        {
            var code = AccountCodePolicy.Generate();
            Assert.Equal(5, code.Length);
            Assert.True(AccountCodePolicy.IsValid(code));
            Assert.True(code[..3].All(char.IsDigit));
            Assert.True(code[3..].All(c => c is >= 'A' and <= 'Z'));
        }
        Assert.Equal("001AB", AccountCodePolicy.PrimaryAdministratorCode);
    }
}
