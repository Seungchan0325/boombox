using Boombox.Core;
using Boombox.Core.Models;
using Boombox.InnerTube.Lyrics;
using Boombox.Views.Helpers;
using Xunit;

namespace Boombox.Tests;

public sealed class NowPlayingTests
{
    private const double Frame = 1.0 / 60;

    private static SpringValue MakeLineSpring() => new(stiffness: 95, dampingRatio: 0.86, precision: 0.1);

    private static int StepUntilSettled(SpringValue spring, double frame = Frame)
    {
        var frames = 0;
        while (!spring.IsSettled && frames < 10_000)
        {
            spring.Step(frame);
            frames++;
        }

        return frames;
    }

    [Theory]
    [InlineData(1.0 / 144)]
    [InlineData(1.0 / 60)]
    [InlineData(1.0 / 10)]
    public void Spring_SettlesOnTheTarget_WithLittleOvershoot_AtAnyFrameRate(double frame)
    {
        var spring = MakeLineSpring();
        spring.SetTarget(-100);
        var lowest = 0.0;
        var seconds = 0.0;
        while (!spring.IsSettled && seconds < 10)
        {
            spring.Step(frame);
            lowest = Math.Min(lowest, spring.Value);
            seconds += frame;
        }

        Assert.Equal(-100, spring.Value);
        Assert.InRange(seconds, 0.3, 1.6);
        Assert.InRange(lowest, -103, -100);
    }

    [Fact]
    public void Spring_KeepsItsVelocity_WhenTheTargetChanges()
    {
        var spring = MakeLineSpring();
        spring.SetTarget(-100);
        for (var i = 0; i < 8; i++)
        {
            spring.Step(Frame);
        }

        var (value, velocity) = (spring.Value, spring.Velocity);
        Assert.True(velocity < -50);

        spring.SetTarget(-200);
        Assert.Equal((value, velocity), (spring.Value, spring.Velocity));
        StepUntilSettled(spring);
        Assert.Equal(-200, spring.Value);
    }

    [Fact]
    public void Spring_WaitsForItsDelay_WhichLaterChangesDoNotExtend()
    {
        var spring = MakeLineSpring();
        spring.SetTarget(50, delay: 0.1);
        spring.Step(0.08);
        Assert.Equal(0, spring.Value);
        Assert.False(spring.IsSettled);

        spring.SetTarget(80, delay: 0.1);
        spring.Step(0.05);
        Assert.True(spring.Value > 0);
        StepUntilSettled(spring);
        Assert.Equal(80, spring.Value);
    }

    [Fact]
    public void Spring_SurvivesALongFrame_AndSnapCancelsEverything()
    {
        var spring = MakeLineSpring();
        spring.SetTarget(100);
        spring.Step(30); // The app was suspended.
        Assert.InRange(spring.Value, 0, 110);

        spring.SetTarget(500, delay: 1);
        spring.Snap(7);
        Assert.True(spring.IsSettled);
        spring.Step(2);
        Assert.Equal(7, spring.Value);
    }

    [Fact]
    public void Lines_FadeWithDistance_ButStayReadableWhileBrowsing()
    {
        double Opacity(int distance) => LyricsVisuals.LineOpacity(distance, false, false);

        Assert.Equal(1, Opacity(0));
        for (var distance = 1; distance < 20; distance++)
        {
            Assert.InRange(Opacity(distance), 0.1, 0.5);
            Assert.True(Opacity(distance + 1) <= Opacity(distance));
            Assert.True(Opacity(-distance) < Opacity(distance));
            Assert.True(LyricsVisuals.LineOpacity(distance, true, false) > 0.6);
            Assert.Equal(1, LyricsVisuals.LineOpacity(-distance, false, true));
        }
    }

    [Fact]
    public void Lines_RippleDownOnlyWhenMovingToTheNextLine()
    {
        double Delay(int index, int from, int to) => LyricsVisuals.StaggerDelay(index, from, to);

        Assert.Equal(0, Delay(3, 4, 5));
        Assert.Equal(0, Delay(4, 4, 5));
        Assert.True(Delay(5, 4, 5) > 0);
        Assert.True(Delay(6, 4, 5) > Delay(5, 4, 5));
        Assert.InRange(Delay(500, 4, 5), 0, 0.4);

        Assert.Equal(0, Delay(9, 5, 4)); // Back
        Assert.Equal(0, Delay(40, 5, 30)); // Seek
        Assert.Equal(0, Delay(9, 5, 5)); // Same line
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Keep it simple", "Keep it simple")]
    [InlineData("테스트 가사", "테|스|트 가|사")]
    [InlineData("night에 (밤)!", "night|에 (|밤|)|!")]
    public void Wrapping_KeepsKoreanWordsTogether(string text, string expected)
    {
        // "!" follows ")", so there's no Korean next to it to join.
        expected = expected.Replace(")|!", ")!");
        Assert.Equal(expected.Replace('|', '\u2060'), LyricsVisuals.KeepWordsTogether(text));
    }

    [Fact]
    public void EdgeFade_HidesALineBeforeTheEdgeCutsIt()
    {
        Assert.Equal(1, LyricsVisuals.EdgeFade(300, 340, 800, 72));
        Assert.Equal(0, LyricsVisuals.EdgeFade(0, 40, 800, 72));
        Assert.Equal(0, LyricsVisuals.EdgeFade(790, 830, 800, 72));
        Assert.InRange(LyricsVisuals.EdgeFade(36, 76, 800, 72), 0.4, 0.6);
        Assert.Equal(1, LyricsVisuals.EdgeFade(0, 10, 0, 72));
    }

    [Fact]
    public void BreakDots_FillFromLeftToRight()
    {
        double[] Dots(double progress) => [.. Enumerable.Range(0, 3).Select(i => LyricsVisuals.BreakDotOpacity(i, progress))];

        Assert.All(Dots(0), static o => Assert.Equal(0.28, o, 3));
        Assert.All(Dots(1), static o => Assert.Equal(1, o, 3));
        var half = Dots(0.5);
        Assert.Equal(1, half[0], 3);
        Assert.InRange(half[1], 0.3, 0.99);
        Assert.Equal(0.28, half[2], 3);
    }

    [Fact]
    public void LongIntro_StartsWithABreak()
    {
        static SyncedLyricLine[] StartingAt(double seconds) => [new(TimeSpan.FromSeconds(seconds), "first")];

        var withBreak = LyricsTimeline.WithIntroBreak(StartingAt(12));
        Assert.Equal((2, TimeSpan.Zero, string.Empty), (withBreak.Count, withBreak[0].Timestamp, withBreak[0].Text));
        Assert.Equal("first", withBreak[1].Text);
        Assert.Equal(0, LyricsTimeline.FindActiveLineIndex(withBreak, TimeSpan.FromSeconds(3)));

        Assert.Single(LyricsTimeline.WithIntroBreak(StartingAt(3.9)));
        Assert.Empty(LyricsTimeline.WithIntroBreak([]));
    }

    private static byte[] MakeCover(int size, Func<int, int, (byte B, byte G, byte R)> color)
    {
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var i = ((y * size) + x) * 4;
                (pixels[i], pixels[i + 1], pixels[i + 2]) = color(x, y);
                pixels[i + 3] = 255;
            }
        }

        return pixels;
    }

    private static double Linear(byte value)
    {
        var c = value / 255.0;
        return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    }

    public static TheoryData<int, int, int> CoverColors => new()
    {
        { 255, 255, 255 }, { 0, 255, 255 }, { 0, 255, 0 }, { 255, 0, 0 }, { 255, 0, 255 }, { 0, 0, 0 }
    };

    [Theory]
    [MemberData(nameof(CoverColors))]
    public void Backdrop_KeepsWhiteTextReadable_OnAnyCover(int b, int g, int r)
    {
        // Half bright, half black: the bright half is the hard case.
        var cover = MakeCover(48, (x, _) => x < 24 ? ((byte)b, (byte)g, (byte)r) : ((byte)0, (byte)0, (byte)0));
        var output = BackdropBlur.Render(cover, 48, 96);

        Assert.Equal(96 * 96 * 4, output.Length);
        for (var i = 0; i < output.Length; i += 4)
        {
            var luminance = (0.0722 * Linear(output[i])) + (0.7152 * Linear(output[i + 1])) + (0.2126 * Linear(output[i + 2]));
            Assert.True(1.05 / (luminance + 0.05) >= 9, $"Contrast is too low at pixel {i / 4}");
            Assert.Equal(255, output[i + 3]);
        }
    }

    [Fact]
    public void Backdrop_IsSmooth_KeepsTheColor_AndIsRepeatable()
    {
        // The harshest input for a blur: a black and green checkerboard.
        var cover = MakeCover(48, (x, y) => (x + y) % 2 == 0 ? ((byte)0, (byte)255, (byte)0) : ((byte)0, (byte)0, (byte)0));
        var output = BackdropBlur.Render(cover, 48, 160);

        Assert.Equal(output, BackdropBlur.Render(cover, 48, 160));
        for (var i = 4; i < output.Length; i += 4)
        {
            if (i / 4 % 160 != 0)
            {
                Assert.True(Math.Abs(output[i + 1] - output[i - 3]) <= 3);
            }

            Assert.True(output[i + 1] > output[i] + 5 && output[i + 1] > output[i + 2] + 5);
        }
    }
}
