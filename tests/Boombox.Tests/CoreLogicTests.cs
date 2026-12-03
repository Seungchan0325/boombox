using Boombox.Auth;
using Boombox.InnerTube.Parsers;
using Boombox.InnerTube.Parsing;
using Boombox.InnerTube.Streaming;
using Boombox.Playback;
using Xunit;

namespace Boombox.Tests;

public sealed class CoreLogicTests
{
    [Fact]
    public void SapisidHashGenerator_ProducesExpectedStandardAndExtendedHashes()
    {
        var generator = new SapisidHashGenerator();

        var header = generator.BuildAuthorizationHeader(
            sapisid: "test_sapisid",
            sapisid1p: "test_1p",
            sapisid3p: "test_3p",
            dataSyncId: "1234567890||",
            origin: "https://music.youtube.com",
            unixTimestampSeconds: 1700000000);

        Assert.NotNull(header);
        Assert.Contains("SAPISIDHASH 1700000000_", header);
        Assert.Contains("SAPISID1PHASH 1700000000_", header);
        Assert.Contains("SAPISID3PHASH 1700000000_", header);
        Assert.Contains("_u", header);
    }

    [Fact]
    public void SapisidHashGenerator_ExtractsUserSessionIdBeforeDoublePipe()
    {
        // Brand account: "pageId||userId" -> the user id on the right.
        Assert.Equal("123", SapisidHashGenerator.ExtractUserSessionId("987654321||123"));
        // Primary account: "userId||".
        Assert.Equal("987654321", SapisidHashGenerator.ExtractUserSessionId("987654321||"));
        Assert.Equal("987654321", SapisidHashGenerator.ExtractUserSessionId("987654321"));
        Assert.Null(SapisidHashGenerator.ExtractUserSessionId("   "));
        Assert.Null(SapisidHashGenerator.ExtractUserSessionId(null));
    }

    [Theory]
    [InlineData(0.0, true, 1.0)]
    [InlineData(-4.5, true, 1.0)]
    [InlineData(6.0, false, 1.0)]
    public void VolumeNormalizationPolicy_DoesNotBoostQuietTracksOrWhenDisabled(double loudnessDb, bool enabled, double expected)
    {
        var gain = VolumeNormalizationPolicy.ComputeGain(loudnessDb, enabled);
        Assert.Equal(expected, gain, precision: 6);
    }

    [Fact]
    public void VolumeNormalizationPolicy_AttenuatesLoudTracksCorrectly()
    {
        var gain = VolumeNormalizationPolicy.ComputeGain(6.0206, normalizationEnabled: true);
        Assert.InRange(gain, 0.49, 0.51);

        var effective = VolumeNormalizationPolicy.ComputeEffectiveVolume(0.8, 6.0206, normalizationEnabled: true);
        Assert.InRange(effective, 0.39, 0.41);
    }

    [Fact]
    public void ParseDurationText_HandlesMinutesAndHours()
    {
        Assert.Equal(new TimeSpan(0, 3, 45), JsonElementExtensions.ParseDurationText("3:45"));
        Assert.Equal(new TimeSpan(1, 2, 3), JsonElementExtensions.ParseDurationText("1:02:03"));
        Assert.Equal(TimeSpan.Zero, JsonElementExtensions.ParseDurationText("invalid"));
    }

    [Fact]
    public void SearchParser_ExtractsTrackMetadataFromMusicResponsiveListItem()
    {
        const string sampleJson = """
        {
          "contents": {
            "tabbedSearchResultsRenderer": {
              "tabs": [
                {
                  "tabRenderer": {
                    "content": {
                      "sectionListRenderer": {
                        "contents": [
                          {
                            "musicShelfRenderer": {
                              "contents": [
                                {
                                  "musicResponsiveListItemRenderer": {
                                    "playlistItemData": { "videoId": "dQw4w9WgXcQ" },
                                    "thumbnail": {
                                      "musicThumbnailRenderer": {
                                        "thumbnail": {
                                          "thumbnails": [
                                            { "url": "https://lh3.googleusercontent.com/small", "width": 60 },
                                            { "url": "https://lh3.googleusercontent.com/large", "width": 226 }
                                          ]
                                        }
                                      }
                                    },
                                    "flexColumns": [
                                      {
                                        "musicResponsiveListItemFlexColumnRenderer": {
                                          "text": { "runs": [ { "text": "Never Gonna Give You Up" } ] }
                                        }
                                      },
                                      {
                                        "musicResponsiveListItemFlexColumnRenderer": {
                                          "text": {
                                            "runs": [
                                              {
                                                "text": "Rick Astley",
                                                "navigationEndpoint": {
                                                  "browseEndpoint": {
                                                    "browseId": "UCuAXFkgsw1L7xaCfnd5JJOw",
                                                    "browseEndpointContextSupportedConfigs": {
                                                      "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ARTIST" }
                                                    }
                                                  }
                                                }
                                              },
                                              { "text": " • " },
                                              {
                                                "text": "Whenever You Need Somebody",
                                                "navigationEndpoint": {
                                                  "browseEndpoint": {
                                                    "browseId": "MPREb_12345",
                                                    "browseEndpointContextSupportedConfigs": {
                                                      "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" }
                                                    }
                                                  }
                                                }
                                              },
                                              { "text": " • " },
                                              { "text": "3:33" }
                                            ]
                                          }
                                        }
                                      }
                                    ]
                                  }
                                }
                              ]
                            }
                          }
                        ]
                      }
                    }
                  }
                }
              ]
            }
          }
        }
        """;

        var tracks = SearchParser.ParseSongs(sampleJson);
        Assert.Single(tracks);
        var track = tracks[0];
        Assert.Equal("dQw4w9WgXcQ", track.VideoId);
        Assert.Equal("Never Gonna Give You Up", track.Title);
        Assert.Equal("Rick Astley", track.ArtistsDisplay);
        Assert.Equal("Whenever You Need Somebody", track.Album?.Title);
        Assert.Equal(new TimeSpan(0, 3, 33), track.Duration);
        Assert.Equal("https://lh3.googleusercontent.com/large", track.ThumbnailUrl);
    }

    [Fact]
    public void AcornimaJintDecipher_Handles2026StringTableXorDispatchAndGProxyStub()
    {
        const string modernBaseJs = """
        (function(g){
        var w="foo{signatureCipher{set{n{reverse{split{join".split("{");
        function ge(a,b,c){return decodeURIComponent(c);}
        function helperSwap(arr){var t=arr[0];arr[0]=arr[arr.length-1];arr[arr.length-1]=t;return arr;}
        function Zl(a,b,s){if(a===8&&b===5693){var arr=s[w[5]]("");helperSwap(arr);arr[w[4]]();return arr[w[6]]("");}return s;}
        function applySig(k,d){if(k.s){var u=Zl(8,5693,ge(40,4898,k.s));d.set("sig",u);}}
        var FCa=-1984365236;
        function qd(a,b,c){
          if(a===7&&b===42){
            var rx=/,(),("[)\]])"]/;
            var unused=new g.l_("cipher");
            if(typeof g.Ga.window==="undefined"&&unused){return "broken";}
            return c.split("").reverse().join("")+"_ok_"+(rx.test("x")?"t":"f")+"_"+(FCa<0?"neg":"pos");
          }
          return c;
        }
        function applyN(d,c){var q=4096,u;u=qd(q^4103,q^4138,c),d[w[q^4098]](w[q^4099],u);}
        })(_yt_player);
        """;

        var bundle = new PlayerScriptBundle("modern2026", 20500, modernBaseJs);
        var decipher = new AcornimaJintDecipher();

        var sig = decipher.DecipherSignature(bundle, "ABCDEF");
        Assert.Equal("AEDCBF", sig);

        var n1 = decipher.TransformNParameter(bundle, "abc123");
        Assert.Equal("321cba_ok_f_neg", n1);

        // Cached second invocation returns identical result
        var n2 = decipher.TransformNParameter(bundle, "abc123");
        Assert.Equal(n1, n2);
    }

    [Fact]
    public void AcornimaJintDecipher_HandlesClassicSignatureAndNArrayFallback()
    {
        const string classicBaseJs = """
        (function(){
        var helpers={rev:function(a){a.reverse();},cut:function(a,b){a.splice(0,b);}};
        function ab(s){var a=s.split("");helpers.cut(a,1);helpers.rev(a);return a.join("");}
        function runSig(s){s&&(s=ab(decodeURIComponent(s)));return s;}
        var nArr=[cd];
        function cd(n){return "n_"+n.split("").reverse().join("");}
        function runN(a){var b;(b=a.get("n"))&&(b=nArr[0](b));return b;}
        })();
        """;

        var bundle = new PlayerScriptBundle("classic2024", 19800, classicBaseJs);
        var decipher = new AcornimaJintDecipher();

        Assert.Equal("21ZY", decipher.DecipherSignature(bundle, "XYZ12"));
        Assert.Equal("n_olleh", decipher.TransformNParameter(bundle, "hello"));
    }

    [Fact]
    public void AcornimaJintDecipher_PrepareReportsWhetherItParsed()
    {
        const string baseJs = """
        (function(){
        var helpers={rev:function(a){a.reverse();}};
        function ab(s){var a=s.split("");helpers.rev(a);return a.join("");}
        function runSig(s){s&&(s=ab(decodeURIComponent(s)));return s;}
        })();
        """;

        var decipher = new AcornimaJintDecipher();
        var bundle = new PlayerScriptBundle("prepare1", 20000, baseJs);

        Assert.True(decipher.Prepare(bundle));
        Assert.False(decipher.Prepare(bundle));

        // Playback preparing it first leaves nothing for the warmup to parse.
        var other = new PlayerScriptBundle("prepare2", 20001, baseJs);
        Assert.Equal("CBA", decipher.DecipherSignature(other, "ABC"));
        Assert.False(decipher.Prepare(other));

        // Same hash, different content (a re-downloaded, previously damaged file): parsed again.
        Assert.True(decipher.Prepare(new PlayerScriptBundle("prepare1", 20000, baseJs + "\n")));
    }

    [Fact]
    public void AcornimaJintDecipher_HandlesEscapedQuotesAndSemicolonDelimiterInStringTable()
    {
        const string escapedQuoteBaseJs = """
        (function(g){
        var aa,fa;w="signatureCipher;quoted\"value\";set;n;reverse;split;join".split(";");
        function ge(a,b,c){return decodeURIComponent(c);}
        function Mo(a,b,s){if(a===14&&b===407){var arr=s[w[5]]("");arr[w[4]]();return arr[w[6]]("");}return s;}
        function applySig(k,d){if(k.s){let l=Mo(14,407,ge(1,2,k.s));d.set("sig",l);}}
        function jb(a,b,c){if(a===12&&b===99){return c+"_"+w[1].length;}return c;}
        function applyN(d,c){var e=1024,u;u=jb(e^1036,e^1123,c),d[w[e^1026]](w[e^1027],u);}
        })(_yt_player);
        """;

        var bundle = new PlayerScriptBundle("9244921b_test", 20550, escapedQuoteBaseJs);
        var decipher = new AcornimaJintDecipher();

        Assert.Equal("fedcba", decipher.DecipherSignature(bundle, "abcdef"));
        Assert.Equal("token1_13", decipher.TransformNParameter(bundle, "token1"));
    }
}
