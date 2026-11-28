using Boombox.Auth;
using Boombox.InnerTube.Parsers;
using Boombox.InnerTube.Parsing;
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
        Assert.Equal("987654321", SapisidHashGenerator.ExtractUserSessionId("987654321||123"));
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
}
