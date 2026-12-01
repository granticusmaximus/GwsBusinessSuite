using GwsBusinessSuite.Application.SentinelAgent;

namespace GwsBusinessSuite.Tests;

public sealed class SentinelDecimalMathTests
{
    [Theory]
    [InlineData("sum", "0.1, 0.2, -0.05", "0.25")]
    [InlineData("average", "1,2,3", "2")]
    [InlineData("difference", "5,2", "3")]
    [InlineData("ratio", "3,2", "1.5")]
    [InlineData("percentage", "1,4", "25")]
    public void CalculatesWithoutBinaryRounding(string operation, string input, string expected) =>
        Assert.Equal(SentinelDecimalMath.Parse(expected)[0], SentinelDecimalMath.Calculate(operation, SentinelDecimalMath.Parse(input)));

    [Fact]
    public void RejectsBadInputAndZeroDivisors()
    {
        Assert.Throws<SentinelAgentToolException>(() => SentinelDecimalMath.Parse("1,,2"));
        Assert.Throws<SentinelAgentToolException>(() => SentinelDecimalMath.Calculate("ratio", [1, 0]));
    }
}
