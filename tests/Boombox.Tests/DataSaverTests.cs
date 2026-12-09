using System.Text.Json;
using Boombox.Core;
using Boombox.Core.Models;
using Boombox.Storage;
using Xunit;

namespace Boombox.Tests;

public sealed class DataSaverTests
{
    [Theory]
    [InlineData(DataSaverMode.Off, false, false)]
    [InlineData(DataSaverMode.Off, true, false)]
    [InlineData(DataSaverMode.MeteredOnly, false, false)]
    [InlineData(DataSaverMode.MeteredOnly, true, true)]
    [InlineData(DataSaverMode.Always, false, true)]
    [InlineData(DataSaverMode.Always, true, true)]
    public void IsActive_FollowsTheModeAndTheConnection(DataSaverMode mode, bool metered, bool expected)
        => Assert.Equal(expected, DataSaverPolicy.IsActive(mode, metered));

    [Theory]
    [InlineData(AudioQuality.High, false, AudioQuality.High)]
    [InlineData(AudioQuality.Normal, false, AudioQuality.Normal)]
    [InlineData(AudioQuality.High, true, AudioQuality.Low)]
    [InlineData(AudioQuality.Normal, true, AudioQuality.Low)]
    [InlineData(AudioQuality.Low, true, AudioQuality.Low)]
    public void StreamingQuality_DropsToLowOnlyWhileActive(AudioQuality chosen, bool active, AudioQuality expected)
        => Assert.Equal(expected, DataSaverPolicy.EffectiveStreamingQuality(chosen, active));

    [Theory]
    [InlineData(true, false, false, false, false)] // Unrestricted (or unknown) cost
    [InlineData(false, false, false, false, true)] // Fixed / variable plan
    [InlineData(true, true, false, false, true)]   // Roaming
    [InlineData(true, false, true, false, true)]   // Over the data limit
    [InlineData(true, false, false, true, true)]   // Approaching it
    public void IsMetered_CountsLimitsAndRoaming(bool unrestricted, bool roaming, bool over, bool approaching, bool expected)
        => Assert.Equal(expected, DataSaverPolicy.IsMetered(unrestricted, roaming, over, approaching));

    [Fact]
    public void Settings_DefaultToMeteredOnly_AlsoForOlderFiles()
    {
        Assert.Equal(DataSaverMode.MeteredOnly, new AppSettings().DataSaver);

        var older = JsonSerializer.Deserialize("""{"Theme":"Dark"}""", StorageJsonContext.Default.AppSettings)!;
        Assert.Equal(DataSaverMode.MeteredOnly, older.DataSaver);

        var json = JsonSerializer.Serialize(new AppSettings(DataSaver: DataSaverMode.Always), StorageJsonContext.Default.AppSettings);
        Assert.Equal(DataSaverMode.Always, JsonSerializer.Deserialize(json, StorageJsonContext.Default.AppSettings)!.DataSaver);
    }
}
