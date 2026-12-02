using Boombox.InnerTube.Streaming;
using Xunit;

namespace Boombox.Tests;

public sealed class PlayerScriptMemoTests : IDisposable
{
    private const string Url = "https://music.youtube.com/s/player/e7620c75/player_ias.vflset/en_US/base.js";
    private readonly string _dir = Directory.CreateTempSubdirectory("boombox-memo-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ReadsBackWhatWasWritten()
    {
        File.WriteAllText(PlayerScriptMemo.ScriptPath(_dir, "e7620c75"), "// script");
        PlayerScriptMemo.Write(_dir, new PlayerScriptMemo.Entry("e7620c75", Url));

        Assert.Equal(new PlayerScriptMemo.Entry("e7620c75", Url), PlayerScriptMemo.Read(_dir));
    }

    [Fact]
    public void IgnoresAScriptThatIsNoLongerCached()
    {
        PlayerScriptMemo.Write(_dir, new PlayerScriptMemo.Entry("e7620c75", Url));

        Assert.Null(PlayerScriptMemo.Read(_dir));
    }

    [Fact]
    public void NewerEntryReplacesTheOlderOne()
    {
        File.WriteAllText(PlayerScriptMemo.ScriptPath(_dir, "b485e332"), "// old");
        File.WriteAllText(PlayerScriptMemo.ScriptPath(_dir, "e7620c75"), "// new");
        PlayerScriptMemo.Write(_dir, new PlayerScriptMemo.Entry("b485e332", Url.Replace("e7620c75", "b485e332")));
        PlayerScriptMemo.Write(_dir, new PlayerScriptMemo.Entry("e7620c75", Url));

        Assert.Equal("e7620c75", PlayerScriptMemo.Read(_dir)?.Hash);
    }

    [Theory]
    [InlineData("")]                        // empty file
    [InlineData("e7620c75")]                // URL missing
    [InlineData("../evil\n" + Url)]         // hash that isn't a plain name
    [InlineData("e7620c75\nhttp://example.com/base.js")] // not HTTPS
    [InlineData("e7620c75\nnot a url")]
    public void IgnoresInvalidFiles(string content)
    {
        File.WriteAllText(PlayerScriptMemo.ScriptPath(_dir, "e7620c75"), "// script");
        File.WriteAllText(Path.Combine(_dir, PlayerScriptMemo.FileName), content);

        Assert.Null(PlayerScriptMemo.Read(_dir));
    }

    [Fact]
    public void DoesNotWriteAnInvalidHash()
    {
        PlayerScriptMemo.Write(_dir, new PlayerScriptMemo.Entry("../evil", Url));

        Assert.False(File.Exists(Path.Combine(_dir, PlayerScriptMemo.FileName)));
    }

    [Fact]
    public void MissingFolderReadsAsNothing()
        => Assert.Null(PlayerScriptMemo.Read(Path.Combine(_dir, "missing")));

    [Fact]
    public void ARealScriptIsUsable()
        => Assert.True(PlayerScriptMemo.IsUsableScript(new string('x', 200_000) + "signatureTimestamp:20000"));

    [Theory]
    [InlineData(500, true)]          // truncated
    [InlineData(200_000, false)]     // an HTML error page of any size
    public void DamagedOrForeignFilesAreNotUsable(int length, bool withTimestamp)
        => Assert.False(PlayerScriptMemo.IsUsableScript(new string('x', length) + (withTimestamp ? "signatureTimestamp" : "")));
}
