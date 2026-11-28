using Boombox.Core.Models;
using Boombox.InnerTube;
using Boombox.InnerTube.Parsers;
using Boombox.Playback;
using Boombox.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Boombox.Tests;

public sealed class Phase2Tests
{
    [Fact]
    public void BrowseFeedParser_ExtractsMoodChipsShelvesAndContinuation()
    {
        const string sampleHomeJson = """
        {
          "contents": {
            "singleColumnBrowseResultsRenderer": {
              "tabs": [
                {
                  "tabRenderer": {
                    "content": {
                      "sectionListRenderer": {
                        "header": {
                          "chipCloudRenderer": {
                            "chips": [
                              {
                                "chipCloudChipRenderer": {
                                  "text": { "runs": [ { "text": "휴식" } ] },
                                  "navigationEndpoint": {
                                    "browseEndpoint": { "browseId": "FEmusic_home", "params": "ggMPOg1uX1JOQWZFeDByc2Jm" }
                                  },
                                  "isSelected": false
                                }
                              }
                            ]
                          }
                        },
                        "contents": [
                          {
                            "musicCarouselShelfRenderer": {
                              "header": {
                                "musicCarouselShelfBasicHeaderRenderer": {
                                  "title": { "runs": [ { "text": "빠른 선곡" } ] }
                                }
                              },
                              "contents": [
                                {
                                  "musicResponsiveListItemRenderer": {
                                    "playlistItemData": { "videoId": "vidHome1" },
                                    "flexColumns": [
                                      { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "에필로그" } ] } } },
                                      { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "아이유" }, { "text": " • " }, { "text": "3:49" } ] } } }
                                    ]
                                  }
                                }
                              ]
                            }
                          },
                          {
                            "musicCarouselShelfRenderer": {
                              "header": {
                                "musicCarouselShelfBasicHeaderRenderer": {
                                  "title": { "runs": [ { "text": "추천 앨범" } ] }
                                }
                              },
                              "contents": [
                                {
                                  "musicTwoRowItemRenderer": {
                                    "title": { "runs": [ { "text": "LILAC" } ] },
                                    "subtitle": { "runs": [ { "text": "앨범 • 아이유" } ] },
                                    "navigationEndpoint": {
                                      "browseEndpoint": {
                                        "browseId": "MPREb_testAlbum1",
                                        "browseEndpointContextSupportedConfigs": {
                                          "browseEndpointContextMusicConfig": { "pageType": "MUSIC_PAGE_TYPE_ALBUM" }
                                        }
                                      }
                                    }
                                  }
                                }
                              ]
                            }
                          }
                        ],
                        "continuations": [
                          { "nextContinuationData": { "continuation": "CONT_HOME_2" } }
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

        var page = BrowseFeedParser.Parse(sampleHomeJson);

        Assert.Single(page.MoodChips);
        Assert.Equal("휴식", page.MoodChips[0].Label);
        Assert.Equal("ggMPOg1uX1JOQWZFeDByc2Jm", page.MoodChips[0].Params);
        Assert.Equal("CONT_HOME_2", page.ContinuationToken);
        Assert.Equal(2, page.Sections.Count);
        Assert.Equal(BrowseSectionLayout.TrackList, page.Sections[0].Layout);
        Assert.Equal("vidHome1", page.Sections[0].Items[0].Track?.VideoId);
        Assert.Equal(BrowseSectionLayout.Carousel, page.Sections[1].Layout);
        Assert.Equal(BrowseItemKind.Album, page.Sections[1].Items[0].Kind);
        Assert.Equal("MPREb_testAlbum1", page.Sections[1].Items[0].BrowseId);
    }

    [Fact]
    public void LibraryAndDetailParsers_ParsesEditablePlaylistSetVideoIdAndContinuation()
    {
        const string samplePlaylistJson = """
        {
          "contents": {
            "twoColumnBrowseResultsRenderer": {
              "tabs": [
                {
                  "tabRenderer": {
                    "content": {
                      "sectionListRenderer": {
                        "contents": [
                          {
                            "musicEditablePlaylistDetailHeaderRenderer": {
                              "header": {
                                "musicResponsiveHeaderRenderer": {
                                  "title": { "runs": [ { "text": "새벽 코딩 플리" } ] },
                                  "subtitle": { "runs": [ { "text": "재생목록 • 2026" } ] }
                                }
                              }
                            }
                          }
                        ]
                      }
                    }
                  }
                }
              ],
              "secondaryContents": {
                "sectionListRenderer": {
                  "contents": [
                    {
                      "musicPlaylistShelfRenderer": {
                        "contents": [
                          {
                            "musicResponsiveListItemRenderer": {
                              "playlistItemData": { "videoId": "abc12345678", "playlistSetVideoId": "SET_VID_001" },
                              "flexColumns": [
                                { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "밤편지" } ] } } },
                                { "musicResponsiveListItemFlexColumnRenderer": { "text": { "runs": [ { "text": "아이유" } ] } } }
                              ],
                              "fixedColumns": [
                                { "musicResponsiveListItemFixedColumnRenderer": { "text": { "runs": [ { "text": "4:13" } ] } } }
                              ]
                            }
                          },
                          {
                            "continuationItemRenderer": {
                              "continuationEndpoint": {
                                "continuationCommand": { "token": "CONT_PL_NEXT" }
                              }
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
        }
        """;

        var detail = LibraryAndDetailParsers.ParseCollectionDetail(samplePlaylistJson, "VLPL_MyList");

        Assert.True(detail.IsOwned);
        Assert.False(detail.IsAlbum);
        Assert.Equal("PL_MyList", detail.PlaylistId);
        Assert.Equal("새벽 코딩 플리", detail.Title);
        Assert.Equal("CONT_PL_NEXT", detail.ContinuationToken);
        var track = Assert.Single(detail.Tracks);
        Assert.Equal("abc12345678", track.VideoId);
        Assert.Equal("SET_VID_001", track.SetVideoId);
        Assert.Equal(TimeSpan.FromSeconds(253), track.Duration);
    }

    [Fact]
    public void QueueParser_ExtractsWatchNextTracksAutomixAndLyricsBrowseId()
    {
        const string sampleNextJson = """
        {
          "contents": {
            "singleColumnMusicWatchNextResultsRenderer": {
              "tabbedRenderer": {
                "watchNextTabbedResultsRenderer": {
                  "tabs": [
                    {
                      "tabRenderer": {
                        "content": {
                          "musicQueueRenderer": {
                            "content": {
                              "playlistPanelRenderer": {
                                "playlistId": "RDAMVMseed1",
                                "contents": [
                                  {
                                    "playlistPanelVideoRenderer": {
                                      "videoId": "seed1",
                                      "title": { "runs": [ { "text": "Seed Track" } ] },
                                      "longBylineText": { "runs": [ { "text": "Artist A" } ] },
                                      "lengthText": { "runs": [ { "text": "3:10" } ] }
                                    }
                                  },
                                  {
                                    "automixPreviewVideoRenderer": {
                                      "content": {
                                        "automixPlaylistVideoRenderer": {
                                          "navigationEndpoint": {
                                            "watchPlaylistEndpoint": {
                                              "playlistId": "RDAMVMnextRadio",
                                              "params": "wAEB"
                                            }
                                          }
                                        }
                                      }
                                    }
                                  }
                                ]
                              }
                            }
                          }
                        }
                      }
                    },
                    {
                      "tabRenderer": {
                        "endpoint": { "browseEndpoint": { "browseId": "MPLYt_12345" } }
                      }
                    }
                  ]
                }
              }
            }
          }
        }
        """;

        var result = QueueParser.ParseWatchNext(sampleNextJson);

        Assert.Single(result.Tracks);
        Assert.Equal("seed1", result.Tracks[0].VideoId);
        Assert.Equal("RDAMVMnextRadio", result.AutomixPlaylistId);
        Assert.Equal("wAEB", result.AutomixParams);
        Assert.Equal("MPLYt_12345", result.LyricsBrowseId);
    }

    [Fact]
    public void QueueOrderState_HandlesShuffleRepeatMoveAndRemoveCorrectly()
    {
        var tracks = Enumerable.Range(1, 5)
            .Select(i => new Track($"v{i}", $"Song {i}", [new ArtistRef("Artist")]))
            .ToList();

        var state = new QueueOrderState();
        state.SetQueue(tracks, startIndex: 1); // Currently on v2
        Assert.Equal("v2", state.CurrentTrack?.VideoId);

        // Move v4 (index 3) before v2 (index 1) -> current index shifts from 1 to 2
        Assert.True(state.Move(3, 1));
        Assert.Equal(2, state.CurrentIndex);
        Assert.Equal("v2", state.CurrentTrack?.VideoId);

        // Shuffle keeps current track v2 anchored at index 0
        state.SetShuffle(true, new Random(42));
        Assert.Equal(0, state.CurrentIndex);
        Assert.Equal("v2", state.CurrentTrack?.VideoId);
        Assert.Equal(5, state.Items.Count);

        // Unshuffle restores original snapshot and locates v2
        state.SetShuffle(false);
        Assert.Equal("v2", state.CurrentTrack?.VideoId);

        // Repeat One stays on same track when advancing from track end
        state.CycleRepeatMode(); // All
        Assert.Equal(RepeatMode.All, state.RepeatMode);
        state.CycleRepeatMode(); // One
        Assert.Equal(RepeatMode.One, state.RepeatMode);
        var beforeIdx = state.CurrentIndex;
        Assert.True(state.TryAdvance(fromTrackEnded: true, out var nextIdx));
        Assert.Equal(beforeIdx, nextIdx);

        // Previous restarts track when >= 3s into playback
        Assert.True(state.TryGoPrevious(TimeSpan.FromSeconds(5), out _, out var restartOnly));
        Assert.True(restartOnly);
    }

    [Fact]
    public void SqliteStorage_PersistsAndRestoresPlaybackStateAndSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"boombox_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var dbPath = Path.Combine(tempDir, "boombox.db");
            var db = new BoomboxDatabase(dbPath);
            db.EnsureInitialized();

            // Verify WAL mode is active
            using (var conn = db.OpenConnection())
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode;";
                var mode = Convert.ToString(cmd.ExecuteScalar());
                Assert.Equal("wal", mode, ignoreCase: true);
            }

            var repo = new PlaybackStateRepository(db);
            var track1 = new Track("vid1", "Song One", [new ArtistRef("IU", "UC123")], new AlbumRef("LILAC", "MPREb_1"), TimeSpan.FromSeconds(210), IsLiked: true);
            var track2 = new Track("vid2", "Song Two", [new ArtistRef("aespa")], Duration: TimeSpan.FromSeconds(185));

            repo.Save(new PersistedPlaybackState(
                CurrentTrack: track2,
                PositionMs: 45_200,
                Volume: 0.65,
                IsMuted: false,
                IsShuffleEnabled: true,
                RepeatMode: RepeatMode.All,
                CurrentIndex: 1,
                Queue: [track1, track2]));

            var loaded = repo.Load();
            Assert.NotNull(loaded);
            Assert.Equal("vid2", loaded!.CurrentTrack?.VideoId);
            Assert.Equal(45_200, loaded.PositionMs);
            Assert.Equal(0.65, loaded.Volume, 2);
            Assert.True(loaded.IsShuffleEnabled);
            Assert.Equal(RepeatMode.All, loaded.RepeatMode);
            Assert.Equal(2, loaded.Queue.Count);
            Assert.True(loaded.Queue[0].IsLiked);

            // SettingsStore round-trip
            var settingsPath = Path.Combine(tempDir, "settings.json");
            var store = new SettingsStore(settingsPath);
            store.Update(s => s with { Theme = "Dark", CodecPreference = CodecPreference.AacFirst, EnableLoudnessNormalization = false });

            var reloadedStore = new SettingsStore(settingsPath);
            Assert.Equal("Dark", reloadedStore.Current.Theme);
            Assert.Equal(CodecPreference.AacFirst, reloadedStore.Current.CodecPreference);
            Assert.False(reloadedStore.Current.EnableLoudnessNormalization);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FeedMemoryCache_StoresRetrievesAndInvalidatesPrefix()
    {
        var cache = new FeedMemoryCache(TimeSpan.FromMinutes(5), maxEntries: 4);
        cache.Set("library:playlists", new[] { new PlaylistSummary("PL1", "Test") });
        cache.Set("browse:FEmusic_home:", new BrowseFeedPage([], []));

        Assert.True(cache.TryGet<PlaylistSummary[]>("library:playlists", out var pls));
        Assert.Single(pls!);

        cache.InvalidatePrefix("library:");
        Assert.False(cache.TryGet<PlaylistSummary[]>("library:playlists", out _));
        Assert.True(cache.TryGet<BrowseFeedPage>("browse:FEmusic_home:", out _));
    }
}
