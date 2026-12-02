using Boombox.InnerTube.Streaming;
using Xunit;

namespace Boombox.Tests;

/// <summary>
/// The call in base.js that runs the n transform and stores the result, as it appeared in three
/// player versions. The table indexes are those of "set" and "n" in each version's string table.
/// </summary>
public sealed class DecipherNCallTests
{
    [Theory]
    // b485e332: every argument and index is key ^ K, joined with a comma.
    [InlineData("&&(u=qd(q^6830,q^4734,c),d[w[q^6863]](w[q^6890],u),z=[]);", 41, 12, "qd", 72, 2200)]
    // 21c1f4b5: a var declaration, then a semicolon.
    [InlineData("{var m=zG(l^260,l^4802,c);d[w[l^294]](w[l^297],m);var p=[]}", 42, 37, "zG", 8, 5070)]
    // e7620c75: a literal first argument and a literal "set" index.
    [InlineData("&&(k=Pi(3,f^2862,\nc),d[w[4]](w[f^60],k),l=[]);", 4, 71, "Pi", 3, 2901)]
    public void ResolvesTheNCall(string js, int setIdx, int nIdx, string expectedFn, int expectedA, int expectedB)
    {
        var match = AcornimaJintDecipher.ModernNDispatchRegex().Match(js);

        Assert.True(match.Success);
        Assert.Equal(expectedFn, match.Groups["nFn"].Value);
        Assert.Equal(match.Groups["dst"].Value, match.Groups["val"].Value);
        Assert.True(AcornimaJintDecipher.TryResolveNCall(match, setIdx, nIdx, out var a, out var b));
        Assert.Equal(expectedA, a);
        Assert.Equal(expectedB, b);
    }

    [Theory]
    // The indexes don't point at "set" and "n" for any single key.
    [InlineData("u=qd(q^6830,q^4734,c),d[w[q^6863]](w[q^6891],u)", 41, 12)]
    // A literal index that isn't "set".
    [InlineData("k=Pi(3,f^2862,c),d[w[5]](w[f^60],k)", 4, 71)]
    // Two different keys.
    [InlineData("u=qd(q^6830,r^4734,c),d[w[q^6863]](w[q^6890],u)", 41, 12)]
    public void RejectsCallsThatDontSetN(string js, int setIdx, int nIdx)
    {
        var match = AcornimaJintDecipher.ModernNDispatchRegex().Match(js);

        Assert.True(match.Success);
        Assert.False(AcornimaJintDecipher.TryResolveNCall(match, setIdx, nIdx, out _, out _));
    }

    [Fact]
    public void RejectsNumbersTooLargeForAnIntWithoutThrowing()
    {
        var match = AcornimaJintDecipher.ModernNDispatchRegex().Match("u=qd(q^6830,q^99999999999,c),d[w[q^6863]](w[q^6890],u)");

        Assert.True(match.Success);
        Assert.False(AcornimaJintDecipher.TryResolveNCall(match, 41, 12, out _, out _));
    }

    [Fact]
    public void ReadsANegativeLiteralArgument()
    {
        var match = AcornimaJintDecipher.ModernNDispatchRegex().Match("k=Pi(-3,f^2862,c),d[w[4]](w[f^60],k)");

        Assert.True(match.Success);
        Assert.True(AcornimaJintDecipher.TryResolveNCall(match, 4, 71, out var a, out var b));
        Assert.Equal(-3, a);
        Assert.Equal(2901, b);
    }

    [Fact]
    public void NeedsTheResultToBeTheValueThatIsSet()
    {
        var match = AcornimaJintDecipher.ModernNDispatchRegex().Match("u=qd(q^6830,q^4734,c),d[w[q^6863]](w[q^6890],z)");

        Assert.True(match.Success);
        Assert.NotEqual(match.Groups["dst"].Value, match.Groups["val"].Value);
    }
}
