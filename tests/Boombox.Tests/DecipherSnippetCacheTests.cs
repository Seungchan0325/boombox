using Boombox.InnerTube.Streaming;
using Xunit;

namespace Boombox.Tests;

/// <summary>Snippets saved after the first parse so later starts don't read or parse base.js.</summary>
public sealed class DecipherSnippetCacheTests : IDisposable
{
    // Both the signature and the n transform are found in this one.
    private const string BaseJs = """
        (function(g){
        var w="foo{signatureCipher{set{n{reverse{split{join".split("{");
        function ge(a,b,c){return decodeURIComponent(c);}
        function helperSwap(arr){var t=arr[0];arr[0]=arr[arr.length-1];arr[arr.length-1]=t;return arr;}
        function Zl(a,b,s){if(a===8&&b===5693){var arr=s[w[5]]("");helperSwap(arr);arr[w[4]]();return arr[w[6]]("");}return s;}
        function applySig(k,d){if(k.s){var u=Zl(8,5693,ge(40,4898,k.s));d.set("sig",u);}}
        function qd(a,b,c){if(a===7&&b===42){return c.split("").reverse().join("")+"_ok";}return c;}
        function applyN(d,c){var q=4096,u;u=qd(q^4103,q^4138,c),d[w[q^4098]](w[q^4099],u);}
        })(_yt_player);
        """;

    private const string Hash = "snip2026";
    private const string ExpectedSig = "AEDCBF";
    private const string ExpectedN = "321cba_ok";

    private readonly string _dir = Directory.CreateTempSubdirectory("boombox-snippets-").FullName;
    private int _loads;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private PlayerScriptBundle Bundle(string source = BaseJs, bool bypass = false)
        => new(Hash, 20500, source.Length, () => { _loads++; return source; }, _dir, bypass);

    private static void AssertDeciphers(AcornimaJintDecipher decipher, PlayerScriptBundle bundle)
    {
        Assert.Equal(ExpectedSig, decipher.DecipherSignature(bundle, "ABCDEF"));
        Assert.Equal(ExpectedN, decipher.TransformNParameter(bundle, "abc123"));
    }

    private DecipherSnippetCache.Entry? ReadSaved()
        => DecipherSnippetCache.Read(_dir, Hash, AcornimaJintDecipher.ExtractorVersion);

    [Fact]
    public void FirstParseSavesSnippetsThatTheNextRunUsesWithoutReadingTheScript()
    {
        Assert.True(new AcornimaJintDecipher().Prepare(Bundle()));
        Assert.Equal(1, _loads);

        var saved = ReadSaved();
        Assert.NotNull(saved);
        Assert.Equal(BaseJs.Length, saved.SourceLength);
        Assert.Equal(20500, saved.SignatureTimestamp);

        // A new process: prepared from the file, base.js isn't read and nothing is parsed.
        var next = new AcornimaJintDecipher();
        Assert.False(next.Prepare(Bundle()));
        AssertDeciphers(next, Bundle());
        Assert.Equal(1, _loads);
    }

    [Fact]
    public void WriteThenReadReturnsTheSameEntry()
    {
        var entry = new DecipherSnippetCache.Entry(
            AcornimaJintDecipher.ExtractorVersion,
            Hash,
            1234,
            20500,
            $"function {AcornimaJintDecipher.SigFunctionName}(s){{return s;}}",
            $"function {AcornimaJintDecipher.NFunctionName}(n){{return n;}}");

        DecipherSnippetCache.Write(_dir, entry);

        Assert.Equal(entry, ReadSaved());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void SnippetsFromAnotherExtractorVersionAreParsedAgain()
    {
        new AcornimaJintDecipher().Prepare(Bundle());
        var saved = ReadSaved()!;
        DecipherSnippetCache.Write(_dir, saved with { ExtractorVersion = AcornimaJintDecipher.ExtractorVersion + 1 });
        Assert.Null(ReadSaved());

        var decipher = new AcornimaJintDecipher();
        Assert.True(decipher.Prepare(Bundle()));
        AssertDeciphers(decipher, Bundle());

        // Rewritten for this version.
        Assert.Equal(AcornimaJintDecipher.ExtractorVersion, ReadSaved()?.ExtractorVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("""{"extractorVersion":1,"scriptHash":"snip2026","sourceLength":10,"signatureTimestamp":1}""")]
    [InlineData("""{"extractorVersion":1,"scriptHash":"other","sourceLength":10,"signatureTimestamp":1,"sigSnippet":"__boombox_decipher_sig","nSnippet":"__boombox_transform_n"}""")]
    [InlineData("""{"extractorVersion":1,"scriptHash":"snip2026","sourceLength":10,"signatureTimestamp":1,"sigSnippet":"function x(){}","nSnippet":"__boombox_transform_n"}""")]
    [InlineData("""{"extractorVersion":"1","scriptHash":"snip2026","sourceLength":10,"signatureTimestamp":1,"sigSnippet":"__boombox_decipher_sig","nSnippet":"__boombox_transform_n"}""")]
    public void DamagedFilesAreIgnoredAndReplaced(string content)
    {
        File.WriteAllText(DecipherSnippetCache.FilePath(_dir, Hash), content);
        Assert.Null(ReadSaved());

        var decipher = new AcornimaJintDecipher();
        Assert.True(decipher.Prepare(Bundle()));
        AssertDeciphers(decipher, Bundle());
        Assert.NotNull(ReadSaved());
    }

    [Fact]
    public void ARedownloadedScriptOfAnotherLengthIsParsedAgain()
    {
        new AcornimaJintDecipher().Prepare(Bundle());

        var changed = BaseJs + "\n";
        Assert.True(new AcornimaJintDecipher().Prepare(Bundle(changed)));
        Assert.Equal(changed.Length, ReadSaved()?.SourceLength);
    }

    [Fact]
    public void AForcedRefreshParsesInsteadOfTrustingSavedSnippets()
    {
        new AcornimaJintDecipher().Prepare(Bundle());
        var decipher = new AcornimaJintDecipher();
        Assert.False(decipher.Prepare(Bundle()));

        Assert.True(decipher.Prepare(Bundle(bypass: true)));
        Assert.Equal(2, _loads);

        // Parsed now: later calls, forced or not, keep that result.
        Assert.False(decipher.Prepare(Bundle(bypass: true)));
        Assert.False(decipher.Prepare(Bundle()));
    }

    [Fact]
    public void FailingSavedSnippetsFallBackToParsingAndAreRewritten()
    {
        DecipherSnippetCache.Write(_dir, new DecipherSnippetCache.Entry(
            AcornimaJintDecipher.ExtractorVersion,
            Hash,
            BaseJs.Length,
            20500,
            $"function {AcornimaJintDecipher.SigFunctionName}(s){{throw new Error('stale');}}",
            $"function {AcornimaJintDecipher.NFunctionName}(n){{return 'enhanced_except_x';}}"));

        var decipher = new AcornimaJintDecipher();
        Assert.False(decipher.Prepare(Bundle()));

        AssertDeciphers(decipher, Bundle());
        Assert.Equal(1, _loads);

        var rewritten = ReadSaved()!;
        Assert.DoesNotContain("stale", rewritten.SigSnippet);
        Assert.DoesNotContain("enhanced_except_", rewritten.NSnippet);
    }

    [Fact]
    public void ANFailureFromSavedSnippetsAloneAlsoParsesAgain()
    {
        new AcornimaJintDecipher().Prepare(Bundle());
        var saved = ReadSaved()!;
        DecipherSnippetCache.Write(_dir, saved with
        {
            NSnippet = $"function {AcornimaJintDecipher.NFunctionName}(n){{throw new Error('stale');}}",
        });

        var decipher = new AcornimaJintDecipher();
        Assert.Equal(ExpectedN, decipher.TransformNParameter(Bundle(), "abc123"));
        Assert.Equal(2, _loads);
    }

    [Fact]
    public void WithoutACacheDirectoryNothingIsSaved()
    {
        var decipher = new AcornimaJintDecipher();
        var bundle = new PlayerScriptBundle(Hash, 20500, BaseJs);

        Assert.True(decipher.Prepare(bundle));
        AssertDeciphers(decipher, bundle);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void AnIncompleteExtractionIsNotSavedAndDropsAnOlderFile()
    {
        DecipherSnippetCache.Write(_dir, new DecipherSnippetCache.Entry(
            AcornimaJintDecipher.ExtractorVersion, Hash, 5, 1,
            AcornimaJintDecipher.SigFunctionName, AcornimaJintDecipher.NFunctionName));

        const string sigOnly = """
            (function(){
            var helpers={rev:function(a){a.reverse();}};
            function ab(s){var a=s.split("");helpers.rev(a);return a.join("");}
            function runSig(s){s&&(s=ab(decodeURIComponent(s)));return s;}
            })();
            """;
        Assert.True(new AcornimaJintDecipher().Prepare(Bundle(sigOnly)));

        Assert.False(File.Exists(DecipherSnippetCache.FilePath(_dir, Hash)));
    }

    [Fact]
    public void PruneOrphansKeepsOnlySnippetsOfCachedScripts()
    {
        File.WriteAllText(PlayerScriptMemo.ScriptPath(_dir, "kept"), "// script");
        File.WriteAllText(DecipherSnippetCache.FilePath(_dir, "kept"), "{}");
        File.WriteAllText(DecipherSnippetCache.FilePath(_dir, "gone"), "{}");

        DecipherSnippetCache.PruneOrphans(_dir);

        Assert.True(File.Exists(DecipherSnippetCache.FilePath(_dir, "kept")));
        Assert.False(File.Exists(DecipherSnippetCache.FilePath(_dir, "gone")));
    }

    [Fact]
    public void ReleasedEnginesAreBuiltAgainOnTheNextCall()
    {
        var decipher = new AcornimaJintDecipher();
        Assert.False(decipher.HasLoadedEngines);

        AssertDeciphers(decipher, Bundle());
        Assert.True(decipher.HasLoadedEngines);

        decipher.ReleaseEngines();
        Assert.False(decipher.HasLoadedEngines);

        Assert.Equal(ExpectedSig, decipher.DecipherSignature(Bundle(), "ABCDEF"));
        Assert.True(decipher.HasLoadedEngines);
        Assert.Equal(1, _loads);
    }
    [Fact]
    public void WarmEnginesBuildsThemAheadOfTheFirstCall()
    {
        var decipher = new AcornimaJintDecipher();
        Assert.False(decipher.WarmEngines()); // nothing prepared yet

        new AcornimaJintDecipher().Prepare(Bundle());
        decipher.Prepare(Bundle());
        Assert.False(decipher.HasLoadedEngines);

        Assert.True(decipher.WarmEngines());
        Assert.True(decipher.HasLoadedEngines);
        Assert.False(decipher.WarmEngines()); // already built

        AssertDeciphers(decipher, Bundle());
        Assert.Equal(1, _loads);
    }

    [Fact]
    public void WarmingASnippetThatDoesNotLoadLeavesTheErrorToTheRealCall()
    {
        var fn = new AcornimaJintDecipher.SandboxedFunction("function f(s) { return s;", "f");

        Assert.False(fn.Warm());
        Assert.False(fn.HasEngine);
        Assert.ThrowsAny<Exception>(() => fn.Invoke("x"));
    }
}
