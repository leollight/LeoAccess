using LeoAccess.Contracts.Authentication;
using Xunit;

namespace LeoAccess.Contracts.Tests;

public sealed class UsernamePolicyTests
{
    [Theory]
    [InlineData("alice")]
    [InlineData("alice-01")]
    [InlineData("a-b-c")]
    public void ValidUsernames_AreAccepted(string value)
    {
        Assert.True(UsernamePolicy.TryValidate(value, out var normalized, out _));
        Assert.Equal(value, normalized);
    }

    [Theory]
    [InlineData("-alice")]
    [InlineData("alice-")]
    [InlineData("alice smith")]
    [InlineData("alice_smith")]
    [InlineData("alice.smith")]
    [InlineData("alice@example")]
    [InlineData("ab")]
    public void InvalidUsernames_AreRejected(string value)
    {
        Assert.False(UsernamePolicy.TryValidate(value, out _, out _));
    }

    [Fact]
    public void EmailLocalPart_BecomesAValidInternalHyphenUsername()
    {
        var value = UsernamePolicy.FromEmailLocalPart("New.User@example.com");
        Assert.True(UsernamePolicy.TryValidate(value, out var normalized, out _));
        Assert.Equal("new-user", normalized);
    }
}
