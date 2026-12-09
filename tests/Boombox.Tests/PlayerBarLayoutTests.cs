using Boombox.Controls;
using Xunit;

namespace Boombox.Tests;

public sealed class PlayerBarLayoutTests
{
    // The dock's margins and borders.
    private const int DockEdges = 26;

    // Windows' invisible resize borders count toward the window's size, but not its content's.
    private const int ResizeBorders = 16;

    [Theory]
    [InlineData(PlayerBarStep.Full, 897)]
    [InlineData(PlayerBarStep.NoMiniPlayer, 861)]
    [InlineData(PlayerBarStep.NoTimeText, 758)]
    [InlineData(PlayerBarStep.TightSpacing, 678)]
    [InlineData(PlayerBarStep.NoOutputDevice, 642)]
    [InlineData(PlayerBarStep.NoDislike, 606)]
    [InlineData(PlayerBarStep.NoShuffleAndRepeat, 538)]
    [InlineData(PlayerBarStep.NoLyrics, 502)]
    [InlineData(PlayerBarStep.NoQueue, 466)]
    [InlineData(PlayerBarStep.NoLike, 430)]
    public void EachStep_EndsWhereItNoLongerFits(PlayerBarStep step, double width)
    {
        Assert.Equal(width, PlayerBarLayout.GetRequiredWidth(step, textScale: 1));
        Assert.Equal(step, PlayerBarLayout.GetStep(width, textScale: 1));
        if (step < PlayerBarStep.NoLike)
        {
            Assert.Equal(step + 1, PlayerBarLayout.GetStep(width - 0.5, textScale: 1));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2.25)]
    public void EverythingFits_InEveryWindowFrom500(double textScale)
    {
        for (var width = 500 - ResizeBorders - DockEdges; width <= 2000; width++)
        {
            var step = PlayerBarLayout.GetStep(width, textScale);
            var required = PlayerBarLayout.GetRequiredWidth(step, textScale);
            Assert.True(required <= width, $"{step} needs {required} of {width}");

            // What was hidden never comes back as the bar gets narrower.
            Assert.True(PlayerBarLayout.GetStep(width - 1, textScale) >= step);
        }
    }

    [Theory]
    [InlineData(PlayerBarStep.Full, 933)]         // 897 + the 32 px button and its 4 px gap
    [InlineData(PlayerBarStep.NoMiniPlayer, 897)]
    [InlineData(PlayerBarStep.NoTimeText, 758)]   // Hidden with the time: no change from here on
    [InlineData(PlayerBarStep.NoLike, 430)]
    public void DataSaverIndicator_IsCountedWhileTheTimeShows(PlayerBarStep step, double width)
    {
        Assert.Equal(width, PlayerBarLayout.GetRequiredWidth(step, textScale: 1, dataSaver: true));
        Assert.Equal(step, PlayerBarLayout.GetStep(width, textScale: 1, dataSaver: true));
    }

    [Fact]
    public void EverythingFits_WithTheDataSaverIndicator()
    {
        for (var width = 500 - ResizeBorders - DockEdges; width <= 2000; width++)
        {
            var step = PlayerBarLayout.GetStep(width, 1, dataSaver: true);
            Assert.True(PlayerBarLayout.GetRequiredWidth(step, 1, dataSaver: true) <= width);
            Assert.True(step >= PlayerBarLayout.GetStep(width, 1)); // Never shows more than without it.
        }
    }

    [Theory]
    [InlineData(1254, 485)] // Even: (1254 - 284) / 2
    [InlineData(897, 306.5)]
    [InlineData(678, 116)] // The title gets 160 first: 678 - 220 - 342
    [InlineData(474, 16)]
    [InlineData(430, 8)] // Less than the 68 its two buttons take, so the column is as wide as those
    public void TransportIsCentered_UnlessTheTitleNeedsTheRoom(double width, double rightColumn)
    {
        var step = PlayerBarLayout.GetStep(width, textScale: 1);
        Assert.Equal(rightColumn, PlayerBarLayout.GetRightColumnMinWidth(width, step));
    }
}
