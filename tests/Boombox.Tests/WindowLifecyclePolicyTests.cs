using Boombox.Controls;
using Boombox.Integration;
using Xunit;

namespace Boombox.Tests;

public sealed class WindowLifecyclePolicyTests
{
    // ── X (close) ──────────────────────────────────────────────────────────────

    [Fact]
    public void SignedIn_X_HidesToTray_WhenTheSettingIsOn()
        => Assert.True(WindowLifecyclePolicy.ShouldHideToTrayOnClose(quitRequested: false, hasTrayIcon: true, isSignedIn: true, minimizeToTrayOnClose: true));

    [Fact]
    public void SignedOut_X_Quits_EvenWithTheSettingOn()
        => Assert.False(WindowLifecyclePolicy.ShouldHideToTrayOnClose(quitRequested: false, hasTrayIcon: true, isSignedIn: false, minimizeToTrayOnClose: true));

    [Theory]
    [InlineData(true, true, true)]   // tray "완전 종료"
    [InlineData(false, false, true)] // no tray icon
    [InlineData(false, true, false)] // setting off
    public void SignedIn_X_Quits_OtherwiseOrOnTrayQuit(bool quitRequested, bool hasTrayIcon, bool minimizeToTray)
        => Assert.False(WindowLifecyclePolicy.ShouldHideToTrayOnClose(quitRequested, hasTrayIcon, isSignedIn: true, minimizeToTray));

    // ── Tray menu ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)] // leaving the mini player always works
    [InlineData(true, true, true)]
    public void MiniPlayerItem_OnlyWhileSignedIn(bool isMiniPlayer, bool isSignedIn, bool expected)
        => Assert.Equal(expected, WindowLifecyclePolicy.IsMiniPlayerItemEnabled(isMiniPlayer, isSignedIn));

    // ── Minimum size ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData(1.0, 480, 480)]
    [InlineData(1.5, 720, 720)]
    [InlineData(1.25, 600, 600)]
    [InlineData(0, 480, 480)]
    public void MinimumSize_ScalesWithDpi(double scale, int width, int height)
        => Assert.Equal((width, height), WindowLifecyclePolicy.GetMinimumWindowSize(scale));

    [Fact]
    public void MinimumWidth_FitsTheSignInColumnAndTheNarrowestPlayerBar()
    {
        // Sign-in column: 360 + 2 × 24 padding.
        Assert.True(WindowLifecyclePolicy.MinWindowWidthDip >= 360 + 48);

        // The shell's player bar spans the window; its narrowest step must fit.
        var narrowest = Enum.GetValues<PlayerBarStep>().Max();
        Assert.True(WindowLifecyclePolicy.MinWindowWidthDip >= PlayerBarLayout.GetRequiredWidth(narrowest, 1.0));
    }

    // ── Sign-in window placement ───────────────────────────────────────────────

    private static readonly PixelRect Screen = new(0, 0, 2560, 1400);

    [Fact]
    public void SignInWindow_OpensRightOfTheSignInPanel_WhenThereIsRoom()
    {
        var owner = new PixelRect(400, 200, 1280, 820);
        var placed = WindowLifecyclePolicy.PlaceSignInWindow(owner, 520, 700, Screen, panelHalfWidth: 204);

        var ownerCenter = owner.X + (owner.Width / 2);
        Assert.Equal(ownerCenter + 204, placed.X);
        Assert.Equal(owner.Y + ((owner.Height - 700) / 2), placed.Y);
        Assert.Equal((520, 700), (placed.Width, placed.Height));
    }

    [Fact]
    public void SignInWindow_OpensLeftOfThePanel_WhenTheRightSideIsOffScreen()
    {
        var owner = new PixelRect(1400, 200, 1100, 820); // centre 1950: no room on the right
        var placed = WindowLifecyclePolicy.PlaceSignInWindow(owner, 520, 700, Screen, panelHalfWidth: 204);

        Assert.Equal(1950 - 204 - 520, placed.X);
        Assert.True(placed.Right <= 1950 - 204); // the panel stays visible
    }

    [Fact]
    public void SignInWindow_FallsBackToCentred_AndStaysOnScreen_WhenNeitherSideFits()
    {
        var small = new PixelRect(0, 0, 1000, 700);
        var owner = new PixelRect(0, 0, 1000, 700);
        var placed = WindowLifecyclePolicy.PlaceSignInWindow(owner, 520, 1050, small, panelHalfWidth: 306);

        Assert.Equal(240, placed.X);
        Assert.Equal(700, placed.Height); // shrunk to the work area
        Assert.True(placed.X >= small.X && placed.Right <= small.Right);
        Assert.True(placed.Y >= small.Y && placed.Bottom <= small.Bottom);
    }
}
