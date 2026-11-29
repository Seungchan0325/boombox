using System.Text.Json;
using Boombox.InnerTube.Parsers;
using Xunit;

namespace Boombox.Tests;

public sealed class ParserRegressionTests
{
    private static JsonElement MenuWithToggle(string defaultIcon, bool? isToggled)
    {
        var toggledJson = isToggled is null ? string.Empty : $", \"isToggled\": {(isToggled.Value ? "true" : "false")}";
        var json = $$"""
        {
          "menu": {
            "menuRenderer": {
              "items": [
                {
                  "toggleMenuServiceItemRenderer": {
                    "defaultIcon": { "iconType": "{{defaultIcon}}" }{{toggledJson}}
                  }
                }
              ]
            }
          }
        }
        """;
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    [Theory]
    [InlineData("UNFAVORITE", null, true)]
    [InlineData("UNFAVORITE", false, true)]
    [InlineData("UNFAVORITE", true, false)]
    [InlineData("FAVORITE", false, false)]
    [InlineData("FAVORITE", true, true)]
    [InlineData("LIKE", true, true)]
    public void ExtractIsLiked_ReadsToggleRelativeToTheDefaultIcon(string icon, bool? isToggled, bool expected)
    {
        Assert.Equal(expected, RendererParsers.ExtractIsLiked(MenuWithToggle(icon, isToggled)));
    }

    [Fact]
    public void ExtractIsLiked_FavoriteWithoutToggleStateIsUnknown()
    {
        Assert.Null(RendererParsers.ExtractIsLiked(MenuWithToggle("FAVORITE", null)));
    }
}
