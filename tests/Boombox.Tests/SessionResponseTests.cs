using Boombox.InnerTube.Parsers;
using Xunit;

namespace Boombox.Tests;

/// <summary>An ended session (HTTP 200, guest menu) must not be read as an account without Premium.</summary>
public class SessionResponseTests
{
    private const string UpgradeItem =
        """{"compactLinkRenderer":{"title":{"runs":[{"text":"Get Music Premium"}]},"navigationEndpoint":{"browseEndpoint":{"browseId":"SPunlimited"}}}}""";

    private const string Header =
        """
        "header":{"activeAccountHeaderRenderer":{"accountName":{"runs":[{"text":"Test User"}]},"accountPhoto":{"thumbnails":[{"url":"//example.com/a.jpg"}]}}},
        """;

    private static string Menu(string loggedIn, string header, string items)
        => """{"responseContext":{"serviceTrackingParams":[{"service":"GFEEDBACK","params":[{"key":"logged_in","value":"LOGGED_IN"}]}]},"actions":[{"openPopupAction":{"popup":{"multiPageMenuRenderer":{HEADER"sections":[{"multiPageMenuSectionRenderer":{"items":[ITEMS]}}]}}}}]}"""
            .Replace("LOGGED_IN", loggedIn, StringComparison.Ordinal)
            .Replace("HEADER", header, StringComparison.Ordinal)
            .Replace("ITEMS", items, StringComparison.Ordinal);

    [Fact]
    public void GuestMenu_IsSignedOut_AndHasNoAccount()
    {
        var json = Menu("0", string.Empty, UpgradeItem);

        Assert.True(SignedOutResponse.IsSignedOut(json));
        Assert.False(AccountMenuAnalysis.Parse(json).HasAccount);
    }

    [Fact]
    public void PremiumMenu_HasAccount_AndNoUpgradeLink()
    {
        var json = Menu("1", Header, string.Empty);
        var menu = AccountMenuAnalysis.Parse(json);

        Assert.False(SignedOutResponse.IsSignedOut(json));
        Assert.Equal(new AccountMenuAnalysis(true, false, "Test User", "https://example.com/a.jpg"), menu);
    }

    [Fact]
    public void FreeMenu_HasUpgradeLink()
    {
        var json = Menu("1", Header, UpgradeItem);

        Assert.False(SignedOutResponse.IsSignedOut(json));
        Assert.True(AccountMenuAnalysis.Parse(json) is { HasAccount: true, HasUpgradeLink: true });
    }

    [Theory]
    [InlineData("""{"responseContext":{"mainAppWebResponseContext":{"loggedOut":true}}}""", true)]
    [InlineData("""{"responseContext":{"mainAppWebResponseContext":{"loggedOut":false}}}""", false)]
    [InlineData("""{ "key": "logged_in", "value": "0" }""", true)]
    [InlineData("""{"key":"logged_in","value":"1"}""", false)]
    [InlineData("""{"title":"\"key\":\"logged_in\",\"value\":\"0\""}""", false)]
    [InlineData("{}", false)]
    [InlineData("", false)]
    public void IsSignedOut_ReadsOnlyTheServersMark(string json, bool expected)
        => Assert.Equal(expected, SignedOutResponse.IsSignedOut(json));

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"activeAccountHeaderRenderer":{"accountPhoto":{"thumbnails":[{"url":1}]}}}""")]
    public void UnreadableMenu_HasNoAccount(string json)
        => Assert.False(AccountMenuAnalysis.Parse(json).HasAccount);
}
