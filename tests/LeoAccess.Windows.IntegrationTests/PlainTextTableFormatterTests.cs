using LeoAccess.Controller.Services;
using Xunit;

namespace LeoAccess.Windows.IntegrationTests;

public sealed class PlainTextTableFormatterTests
{
    [Fact]
    public void Format_PadsEveryValueUnderItsHeading_WithoutTruncatingLongValues()
    {
        var text = PlainTextTableFormatter.Format(
            ["Host", "Reference", "Email"],
            [
                ["TEE MI", "INV_a_very_long_reference_value", "leoaccess.online@gmail.com"],
                ["B", "REF2", "a@b.co"]
            ]);

        var lines = text
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        var referenceColumn = lines[0].IndexOf("Reference", StringComparison.Ordinal);
        var emailColumn = lines[0].IndexOf("Email", StringComparison.Ordinal);
        Assert.True(referenceColumn > 0);
        Assert.True(emailColumn > referenceColumn);

        Assert.Equal(referenceColumn, lines[1].IndexOf("INV_a_very_long_reference_value", StringComparison.Ordinal));
        Assert.Equal(emailColumn, lines[1].IndexOf("leoaccess.online@gmail.com", StringComparison.Ordinal));
        Assert.Equal(referenceColumn, lines[2].IndexOf("REF2", StringComparison.Ordinal));
        Assert.Equal(emailColumn, lines[2].IndexOf("a@b.co", StringComparison.Ordinal));
    }
}
