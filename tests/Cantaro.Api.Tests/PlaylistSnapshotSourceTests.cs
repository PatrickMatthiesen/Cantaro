using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistSnapshotSourceTests
{
    private const string AccountId = "provider-account";

    [Fact]
    public async Task SpotifyCaptureKeepsOccurrencesWithoutResolvingUntilMaterialization()
    {
        await using var fixture = await Fixture.CreateAsync("spotify", SpotifyResponses(
            [SpotifySlot("second"), SpotifySlot("first"), SpotifySlot("second")]));
        var captured = await CaptureAsync(fixture);

        AssertCapture(captured, fixture, [("second", true, null), ("first", true, null), ("second", true, null)]);
        await AssertNoIngestionAsync(fixture.Db);

        var snapshot = await captured.MaterializeAsync(null, default);

        Assert.Equal("revision", snapshot.Revision);
        Assert.Equal(["second", "first", "second"], snapshot.Tracks.Select(item => item.ExternalId));
        Assert.All(snapshot.Tracks, item =>
        {
            Assert.NotNull(item.TrackId);
            Assert.NotNull(item.ObservationId);
        });
        Assert.Equal(snapshot.Tracks[0].ObservationId, snapshot.Tracks[2].ObservationId);
        Assert.Equal(2, await fixture.Db.TrackObservations.CountAsync());
        Assert.Empty(fixture.Wire.Remaining);
    }

    [Fact]
    public async Task SpotifyCapturePreservesOpaqueSlotsAndStrictReadsRejectThem()
    {
        var items = new[] { SpotifySlot("second"), new { is_local = false, item = (object?)null }, SpotifySlot("second") };
        await using var fixture = await Fixture.CreateAsync("spotify",
            [..SpotifyResponses(items), ..SpotifyResponses(items).Skip(1)]);

        var captured = await CaptureAsync(fixture);

        AssertCapture(captured, fixture, [("second", true, null), ("!unavailable:1", false, null), ("second", true, null)]);
        Assert.Equal("incomplete_playlist",
            (await Assert.ThrowsAsync<PlatformApiException>(() => captured.MaterializeAsync(null, default))).Code);
        Assert.Equal("incomplete_playlist",
            (await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Provider.ReadAsync(fixture.Account, "playlist", default))).Code);
        await AssertNoIngestionAsync(fixture.Db);
        Assert.Empty(fixture.Wire.Remaining);
    }

    [Fact]
    public async Task SpotifyImportKeepsOpaqueSlotsAndImportsOnlyTheKnownSongs()
    {
        var items = new[] { SpotifySlot("first"), new { is_local = true, item = (object?)null }, SpotifySlot("last") };
        await using var fixture = await Fixture.CreateAsync("spotify", SpotifyResponses(items).ToArray());
        var coordinator = new PlaylistSyncCoordinator(fixture.Db, [fixture.Provider], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        var playlistId = await coordinator.ImportAsync(fixture.Account, "spotify", "playlist", default);

        var link = await fixture.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(playlistId, link.PlaylistId);
        Assert.Equal(("partial", "unavailable_items"), (link.LastSyncStatus, link.LastSyncIssueCode));
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(["first", "last"], await fixture.Db.PlaylistEntries.OrderBy(entry => entry.Position)
            .Select(entry => entry.TrackObservation!.ExternalId).ToArrayAsync());
        var slots = await fixture.Db.PlaylistSourceOccurrences.OrderBy(slot => slot.Position).ToArrayAsync();
        Assert.Equal(["first", "!unavailable:1", "last"], slots.Select(slot => slot.ExternalId));
        Assert.False(slots[1].IsAvailable);
        Assert.Null(slots[1].EntryId);
        Assert.Empty(fixture.Wire.Remaining);
    }

    [Fact]
    public async Task YouTubeCaptureKeepsUnavailableAndRepeatedOccurrencesAcrossPages()
    {
        var metadata = YouTubeMetadata("playlist", 4);
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", metadata),
            ("playlistItems", new { items = new[] { YouTubeSlot("item-0", "song", 0), YouTubeSlot("item-1", null, 1) },
                nextPageToken = "next" }),
            ("playlistItems", new { items = new[] { YouTubeSlot("item-2", "missing", 2), YouTubeSlot("item-3", "song", 3) } }),
            ("playlists", metadata),
            ("videos", new { items = new[] { YouTubeVideo("song") } })
        ]);
        var captured = await CaptureAsync(fixture);

        AssertCapture(captured, fixture,
            [("song", true, "item-0"), ("!unavailable:item-1", false, "item-1"), ("missing", false, "item-2"), ("song", true, "item-3")]);
        await AssertNoIngestionAsync(fixture.Db);
        Assert.Empty(fixture.Wire.Remaining);
        var videoIds = QueryHelpers.ParseQuery(Assert.Single(fixture.Wire.VideoRequests).Query)["id"].ToString().Split(',');
        Assert.Equal(["missing", "song"], videoIds.Order(StringComparer.Ordinal));

        var snapshot = await captured.MaterializeAsync(null, default);

        Assert.Equal(captured.Membership.Tracks.Select(item => (item.ExternalId, item.RemoteItemId, item.IsAvailable)),
            snapshot.Tracks.Select(item => (item.ExternalId, item.RemoteItemId, item.IsAvailable)));
        var observation = await fixture.Db.TrackObservations.SingleAsync();
        Assert.Equal("song", observation.ExternalId);
        Assert.Equal(observation.Id, snapshot.Tracks[0].ObservationId);
        Assert.Equal(observation.Id, snapshot.Tracks[3].ObservationId);
        Assert.Null(snapshot.Tracks[1].ObservationId);
        Assert.Null(snapshot.Tracks[2].ObservationId);
        Assert.Equal("song", (await fixture.Db.ProviderCatalogItems.SingleAsync()).ExternalId);
        Assert.Equal(observation.Id, (await fixture.Db.TrackMatchQueueItems.SingleAsync()).TrackObservationId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YouTubeReadsDistinctVideosInBoundedBatchesAndRetainsSlotOrder(bool preflight)
    {
        var ids = Enumerable.Range(0, 252).Select(i => $"video-{i}").ToArray();
        string?[] orderedIds = [.. ids, ids[0], null, ids[51], ids[0]];
        var pages = orderedIds.Select((id, index) => YouTubeSlot($"slot-{index}", id, index)).Chunk(40).ToArray();
        var metadata = YouTubeMetadata("playlist", orderedIds.Length);
        var pageResponses = pages.Select((items, index) => ("playlistItems", (object)new
        {
            items, nextPageToken = index + 1 < pages.Length ? $"page-{index + 1}" : null
        }));
        await using var fixture = await Fixture.CreateAsync("youtube",
            [("playlists", metadata), .. pageResponses, ("playlists", metadata)]);
        var requestsInFlight = new ConcurrentDictionary<int, byte>();
        var fullBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchNumber = 0;
        fixture.Wire.ReadVideos = async (batch, ct) =>
        {
            Assert.Equal(pages.Length, fixture.Wire.PageRequests.Count);
            var request = Interlocked.Increment(ref batchNumber);
            requestsInFlight.TryAdd(request, 0);
            Assert.InRange(requestsInFlight.Count, 1, 4);
            if (request == 4) fullBatch.SetResult();
            await fullBatch.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            requestsInFlight.TryRemove(request, out _);
            return new { items = batch.Reverse().Select(YouTubeVideo).ToArray() };
        };
        var expectedTracks = orderedIds.Select((id, index) => new PlaylistRemoteTrack(id ?? $"!unavailable:slot-{index}",
            null, null, "Song", index, id is not null, RemoteItemId: $"slot-{index}")).ToArray();

        if (preflight)
        {
            var expected = new PlaylistRemoteSnapshot("playlist", "Songs", expectedTracks, "revision", true, 1)
            {
                CapturedAccount = new(fixture.Account, "youtube", AccountId, 7)
            };
            var result = await ((IYouTubePlaylistClient)fixture.YouTube!).GetPlaylistWritePreflightAsync(fixture.Account,
                "playlist", expected, default);
            Assert.Equal(orderedIds.Select((id, position) => ($"slot-{position}", id, (long?)position, id is not null)),
                result.Select(item => (item.Id, item.VideoId, item.Position, item.IsAvailable)));
        }
        else
        {
            var tracks = (await CaptureAsync(fixture)).Membership.Tracks;
            Assert.Equal(expectedTracks.Select(track => (track.RemoteItemId, track.ExternalId, track.Position, track.IsAvailable)),
                tracks.Select(track => (track.RemoteItemId, track.ExternalId, track.Position, track.IsAvailable)));
        }

        var batches = fixture.Wire.VideoRequests.Select(uri => QueryHelpers.ParseQuery(uri.Query)["id"].ToString().Split(',')).ToArray();
        Assert.Equal(6, batches.Length);
        Assert.All(batches, batch => Assert.InRange(batch.Length, 1, 50));
        Assert.Equal(ids.Order(StringComparer.Ordinal), batches.SelectMany(batch => batch).Order(StringComparer.Ordinal));
        Assert.Equal(Enumerable.Range(0, pages.Length).Select(i => i == 0 ? "" : $"page-{i}"),
            fixture.Wire.PageRequests.Select(uri => QueryHelpers.ParseQuery(uri.Query).GetValueOrDefault("pageToken").ToString()));
        Assert.Empty(fixture.Wire.Remaining);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Fact]
    public async Task YouTubePreflightRejectsStaleCapturedAccountBeforeNetworkReads()
    {
        await using var fixture = await Fixture.CreateAsync("youtube", []);
        var expected = new PlaylistRemoteSnapshot("playlist", "Songs", [], "revision")
        {
            CapturedAccount = new(fixture.Account, "youtube", AccountId, 6)
        };
        var client = (IYouTubePlaylistClient)fixture.YouTube!;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            client.GetPlaylistWritePreflightAsync(fixture.Account, "playlist", expected, default));
        Assert.Equal("remote_changed", failure.Code);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("etag")]
    [InlineData("membership")]
    [InlineData("ongoing")]
    public async Task YouTubeCaptureVerifiesDriftWithOneIndependentOrderedScan(string drift)
    {
        var before = YouTubeMetadata("playlist", 2);
        var title = drift == "name" ? "Renamed" : "Songs";
        var after = YouTubeMetadata("playlist", 2, drift == "name" ? "revision" : "new-revision", title);
        var firstPage = new { items = new[] { YouTubeSlot("slot-0", "video-0", 0) }, nextPageToken = "next" };
        var secondPage = new { items = new[] { YouTubeSlot("slot-1", "video-1", 1) } };
        var recovered = drift is "name" or "etag";
        var responses = new List<(string, object)>
        {
            ("playlists", before), ("playlistItems", firstPage), ("playlistItems", secondPage), ("playlists", after),
            ("playlistItems", firstPage),
            ("playlistItems", drift == "membership" ? new { items = new[] { YouTubeSlot("replacement", "video-1", 1) } } : secondPage),
            ("playlists", drift == "ongoing" ? YouTubeMetadata("playlist", 2, "third-revision") : after)
        };
        if (recovered)
            responses.Add(("videos", new { items = new[] { YouTubeVideo("video-0"), YouTubeVideo("video-1") } }));
        await using var fixture = await Fixture.CreateAsync("youtube", [.. responses]);

        if (recovered)
        {
            var captured = await CaptureAsync(fixture);
            Assert.Equal(title, captured.Membership.Name);
            Assert.Equal(drift == "name" ? "revision" : "new-revision", captured.Membership.Revision);
            Assert.Equal(["slot-0", "slot-1"], captured.Membership.Tracks.Select(track => track.RemoteItemId));
            Assert.Single(fixture.Wire.VideoRequests);
        }
        else
        {
            Assert.Equal("incomplete_playlist", (await Assert.ThrowsAsync<PlatformApiException>(() => CaptureAsync(fixture))).Code);
            Assert.Empty(fixture.Wire.VideoRequests);
        }
        Assert.Equal(["", "next", "", "next"],
            fixture.Wire.PageRequests.Select(uri => QueryHelpers.ParseQuery(uri.Query).GetValueOrDefault("pageToken").ToString()));
        Assert.Empty(fixture.Wire.Remaining);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Fact]
    public async Task YouTubeCaptureRejectsDuplicateSlotIdsEvenWhenTheCountAndRevisionMatch()
    {
        var metadata = YouTubeMetadata("playlist", 2);
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", metadata),
            ("playlistItems", new { items = new[] { YouTubeSlot("slot", "first", 0) }, nextPageToken = "next" }),
            ("playlistItems", new { items = new[] { YouTubeSlot("slot", "second", 1) } }),
            ("playlists", metadata)
        ]);

        Assert.Equal("incomplete_playlist", (await Assert.ThrowsAsync<PlatformApiException>(() => CaptureAsync(fixture))).Code);
        Assert.Empty(fixture.Wire.VideoRequests);
        Assert.Empty(fixture.Wire.Remaining);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Theory]
    [InlineData(401, "authError", "destination_unavailable")]
    [InlineData(403, "quotaExceeded", "youtube_rate_limited")]
    [InlineData(503, "backendError", "youtube_unavailable")]
    [InlineData(0, "Connection reset", "youtube_unavailable")]
    public async Task YouTubeVideoFailuresAreSurfacedWithoutReplay(int status, string reason, string code)
    {
        var metadata = YouTubeMetadata("playlist", 1);
        object failure = status == 0 ? new HttpRequestException(reason) : new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                error = new { code = status, message = reason, errors = new[] { new { reason } } }
            }), Encoding.UTF8, "application/json")
        };
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", metadata),
            ("playlistItems", new { items = new[] { YouTubeSlot("slot", "video", 0) } }),
            ("playlists", metadata),
            ("videos", failure)
        ]);

        Assert.Equal(code, (await Assert.ThrowsAsync<PlatformApiException>(() => CaptureAsync(fixture))).Code);
        Assert.Single(fixture.Wire.VideoRequests);
        Assert.Empty(fixture.Wire.Remaining);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Fact]
    public async Task YouTubeOwnedMetadataReadsOneRequestAndRejectsOtherChannels()
    {
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", YouTubeMetadata("playlist", 4)),
            ("playlists", YouTubeMetadata("playlist", 4, channelId: "another-channel"))
        ]);
        var metadata = await fixture.YouTube!.GetOwnedPlaylistMetadataAsync(fixture.Account, "playlist", default);
        Assert.Equal(("Songs", "revision", 4L), (metadata.Name, metadata.Revision, metadata.ItemCount));
        Assert.Equal(7, metadata.Account.TokenVersion);
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            fixture.YouTube.GetOwnedPlaylistMetadataAsync(fixture.Account, "playlist", default));
        Assert.Equal("destination_unavailable", failure.Code);
        Assert.Empty(fixture.Wire.PageRequests);
        Assert.Empty(fixture.Wire.VideoRequests);
        Assert.Empty(fixture.Wire.Remaining);
    }

    [Fact]
    public async Task YouTubeConcurrentRejectionsShareOneReconnectCheck()
    {
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        var handler = new YouTubeService.AccessRejectionHandler(_ =>
        {
            Interlocked.Increment(ref checks);
            return release.Task;
        });
        using var response = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var args = new HandleUnsuccessfulResponseArgs { Response = response };
        var requests = Enumerable.Range(0, 4)
            .Select(_ => Assert.ThrowsAsync<PlatformReconnectRequiredException>(() => handler.HandleResponseAsync(args)))
            .ToArray();
        release.SetResult(true);
        await Task.WhenAll(requests);
        Assert.Equal(1, checks);
    }

    [Fact]
    public async Task YouTubeMaterializationKeepsHeldOccurrenceAndIngestsAnUnrelatedSlot()
    {
        var metadata = YouTubeMetadata("playlist", 2);
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", metadata),
            ("playlistItems", new { items = new[] { YouTubeSlot("held-slot", "held-video", 0), YouTubeSlot("new-slot", "new-video", 1) } }),
            ("playlists", metadata),
            ("videos", new { items = new[] { YouTubeVideo("held-video"), YouTubeVideo("new-video") } })
        ]);
        var account = fixture.Account;
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = account.UserId, Name = "Songs" };
        var mapping = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = account.UserId, Service = "youtube",
            ConnectedServiceAccountId = account.ConnectedServiceAccountId, ExternalAccountId = AccountId,
            ServicePlaylistId = "playlist", State = "active", SyncMode = "bidirectional"
        };
        var existingTrack = new Track { Id = Guid.NewGuid() };
        var source = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = account.UserId, SourceType = "youtube", ExternalId = "held-video",
            TrackId = existingTrack.Id, MatchStatus = TrackMatchingStatuses.Matched, InputKind = ObservationInputKind.Reference,
            UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        };
        var heldEntry = new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = account.UserId,
            TrackObservationId = source.Id, SourceService = "youtube"
        };
        var otherEntry = new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = account.UserId, TrackId = existingTrack.Id, Position = 1
        };
        var receipt = new PlaylistSyncItem(null, source.Id, source.ExternalId, "youtube",
            PlaylistDestinationBinding.From(mapping, heldEntry)) { RemoteItemId = "held-slot" };
        mapping.BaselineJson = new PlaylistSyncBaseline([receipt]).Serialize();
        fixture.Db.AddRange(playlist, mapping, existingTrack, source, heldEntry, otherEntry);
        await fixture.Db.SaveChangesAsync();

        var captured = await CaptureAsync(fixture);
        var snapshot = await captured.MaterializeAsync(mapping.Id, default);

        var held = snapshot.Tracks[0];
        Assert.Equal(captured.Membership.Tracks[0], held with { ReadScope = null });
        Assert.Equal(receipt, held.ReadScope?.Held?.Receipt);
        Assert.Equal(existingTrack.Id, held.ReadScope?.Held?.CandidateTrackId);
        var ingested = snapshot.Tracks[1];
        Assert.NotNull(ingested.ObservationId);
        Assert.Equal(ingested.ObservationId, (await fixture.Db.TrackMatchQueueItems.SingleAsync()).TrackObservationId);
        var saved = await fixture.Db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == source.Id);
        Assert.Equal(source.UpdatedAt, saved.UpdatedAt);
        Assert.Equal(ObservationInputKind.Reference, saved.InputKind);
        Assert.Equal(existingTrack.Id, saved.TrackId);
        Assert.Empty(fixture.Wire.Remaining);
    }

    [Fact]
    public async Task YouTubeEmptyMetadataResponseIsNotAnEmptyPlaylistUntilTheExactIdIsVisible()
    {
        var metadata = YouTubeMetadata("playlist", 0);
        await using var fixture = await Fixture.CreateAsync("youtube",
        [
            ("playlists", new { items = Array.Empty<object>() }),
            ("playlists", metadata),
            ("playlistItems", new { items = Array.Empty<object>() }),
            ("playlists", metadata)
        ]);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => CaptureAsync(fixture));
        Assert.Equal("youtube_playlist_unavailable", error.Code);
        Assert.Equal(404, error.StatusCode);
        Assert.Equal(3, fixture.Wire.Remaining.Count);
        await AssertNoIngestionAsync(fixture.Db);

        AssertCapture(await CaptureAsync(fixture), fixture, []);
        Assert.Empty(fixture.Wire.Remaining);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Theory]
    [InlineData("spotify", "wrong-playlist", "spotify_playlist_invalid_response")]
    [InlineData("spotify", "partial", "spotify_playlist_incomplete_response")]
    [InlineData("spotify", "revision-changed", "incomplete_playlist")]
    [InlineData("youtube", "wrong-playlist", "youtube_playlist_unavailable")]
    [InlineData("youtube", "partial", "incomplete_playlist")]
    public async Task CaptureRejectsUnverifiedMembership(string service, string failure, string code)
    {
        var wrongPlaylist = failure == "wrong-playlist";
        var partial = failure == "partial";
        var revision = failure == "revision-changed" ? "changed" : "revision";
        var id = wrongPlaylist ? "different-playlist" : "playlist";
        (string, object)[] responses = service == "spotify"
            ? SpotifyResponses([SpotifySlot("song")], id, partial ? 2 : 1, revision)
            :
            [
                ("playlists", YouTubeMetadata(id, partial ? 2 : 1)),
                ("playlistItems", new { items = new[] { YouTubeSlot("item-0", "song", 0) } }),
                ("playlists", YouTubeMetadata("playlist", partial ? 2 : 1, revision))
            ];
        await using var fixture = await Fixture.CreateAsync(service, responses);

        Assert.Equal(code, (await Assert.ThrowsAsync<PlatformApiException>(() => CaptureAsync(fixture))).Code);
        await AssertNoIngestionAsync(fixture.Db);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task MaterializationRechecksTheCapturedTokenVersion(string service)
    {
        var metadata = YouTubeMetadata("playlist", 1);
        await using var fixture = await Fixture.CreateAsync(service, service == "spotify"
            ? SpotifyResponses([SpotifySlot("song")])
            :
            [
                ("playlists", metadata),
                ("playlistItems", new { items = new[] { YouTubeSlot("item-0", "song", 0) } }),
                ("playlists", metadata),
                ("videos", new { items = new[] { YouTubeVideo("song") } })
            ]);
        var captured = await CaptureAsync(fixture);
        await fixture.Db.ConnectedServiceAccounts.ExecuteUpdateAsync(
            update => update.SetProperty(account => account.TokenVersion, account => account.TokenVersion + 1));

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => captured.MaterializeAsync(null, default));

        Assert.Equal(service + "_account_changed", error.Code);
        await AssertNoIngestionAsync(fixture.Db);
        Assert.Empty(fixture.Wire.Remaining);
    }

    private static Task<PlaylistCapturedRead> CaptureAsync(Fixture fixture)
        => ((IPlaylistSnapshotSource)fixture.Provider).CaptureAsync(fixture.Account, "playlist", default);

    private static void AssertCapture(PlaylistCapturedRead captured, Fixture fixture,
        (string ExternalId, bool IsAvailable, string? RemoteItemId)[] occurrences)
    {
        Assert.Equal(fixture.Account, captured.Account.Context);
        Assert.Equal(fixture.Provider.PlatformId, captured.Account.Service);
        Assert.Equal(AccountId, captured.Account.ExternalAccountId);
        Assert.Equal(7, captured.Account.TokenVersion);
        Assert.Equal("playlist", captured.Membership.Id);
        Assert.Equal("revision", captured.Membership.Revision);
        Assert.True(captured.Membership.IsComplete);
        Assert.Equal(occurrences.Count(item => !item.IsAvailable), captured.Membership.UnavailableItemCount);
        Assert.Equal(occurrences, captured.Membership.Tracks.Select(item => (item.ExternalId, item.IsAvailable, item.RemoteItemId)));
        Assert.All(captured.Membership.Tracks, (item, index) =>
        {
            Assert.Equal(index, item.Position);
            Assert.Null(item.TrackId);
            Assert.Null(item.ObservationId);
            Assert.Null(item.ReadScope);
            Assert.Null(item.DestinationBinding);
        });
    }

    private static async Task AssertNoIngestionAsync(ApplicationDbContext db)
    {
        Assert.False(await db.Tracks.AnyAsync());
        Assert.False(await db.TrackObservations.AnyAsync());
        Assert.False(await db.ProviderCatalogItems.AnyAsync());
        Assert.False(await db.TrackMatchQueueItems.AnyAsync());
    }

    private static (string Path, object Body)[] SpotifyResponses(object[] items, string id = "playlist",
        int? total = null, string afterRevision = "revision")
        =>
        [
            ("/v1/me", new { id = AccountId }),
            ("/v1/playlists/playlist", new { id, name = "Songs", snapshot_id = "revision" }),
            ("/v1/playlists/playlist/items", new { items, total = total ?? items.Length }),
            ("/v1/playlists/playlist", new { id, name = "Songs", snapshot_id = afterRevision })
        ];

    private static object SpotifySlot(string id) => new
    {
        is_local = false,
        item = new { id, type = "track", name = id, duration_ms = 180000, artists = new[] { new { name = "Artist" } } }
    };

    private static object YouTubeMetadata(string id, int itemCount, string revision = "revision",
        string title = "Songs", string channelId = AccountId)
        => new { items = new[] { new { id, etag = revision, snippet = new { title, channelId }, contentDetails = new { itemCount } } } };

    private static object YouTubeSlot(string itemId, string? videoId, int position)
        => new { id = itemId, snippet = new { position, title = "Playlist song", playlistId = "playlist" },
            contentDetails = new { videoId }, status = new { privacyStatus = "public" } };

    private static object YouTubeVideo(string id)
        => new { id, snippet = new { title = "Public song", channelTitle = "Artist" },
            contentDetails = new { duration = "PT3M" }, status = new { privacyStatus = "public" } };

    private sealed class Wire(IEnumerable<(string Path, object Body)> responses)
        : HttpMessageHandler, Google.Apis.Http.IHttpClientFactory
    {
        public ConcurrentQueue<(string Path, object Body)> Remaining { get; } = new(responses);
        public ConcurrentQueue<Uri> PageRequests { get; } = new();
        public ConcurrentQueue<Uri> VideoRequests { get; } = new();
        public Func<string[], CancellationToken, Task<object>>? ReadVideos { get; set; }

        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
            => new(new ConfigurableMessageHandler(this));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var endpoint = path.Split('/')[^1];
            if (endpoint == "playlistItems") PageRequests.Enqueue(uri);
            if (endpoint == "videos")
            {
                VideoRequests.Enqueue(uri);
                if (ReadVideos is { } read)
                    return JsonResponse(await read(QueryHelpers.ParseQuery(uri.Query)["id"].ToString().Split(','), ct));
            }
            Assert.True(Remaining.TryDequeue(out var expected), $"Unexpected GET {path}");
            Assert.Equal(expected.Path, expected.Path.StartsWith('/') ? path : endpoint);
            if (expected.Body is Exception error) throw error;
            return expected.Body is HttpResponseMessage response ? response : JsonResponse(expected.Body);
        }

        private static HttpResponseMessage JsonResponse(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
    }

    private sealed class Fixture(SqliteConnection connection, HttpClient http, ApplicationDbContext db,
        Wire wire, IPlaylistSyncProvider provider, PlatformAccountContext account, YouTubeService? youtube) : IAsyncDisposable
    {
        public ApplicationDbContext Db { get; } = db;
        public Wire Wire { get; } = wire;
        public IPlaylistSyncProvider Provider { get; } = provider;
        public PlatformAccountContext Account { get; } = account;
        public YouTubeService? YouTube { get; } = youtube;

        public static async Task<Fixture> CreateAsync(string service, (string Path, object Body)[] responses)
        {
            var connectionString = $"Data Source=playlist-capture-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connectionString).Options;
            var db = new ApplicationDbContext(dbOptions);
            await db.Database.EnsureCreatedAsync();
            var user = new User { UserName = "capture-user", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.Users.Add(user);
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            var connectionRow = new ConnectedServiceAccount
            {
                User = user, Service = service, ExternalAccountId = AccountId, TokenVersion = 7,
                EncryptedAccessToken = encryption.Encrypt("fresh-token"), TokenExpiresAt = DateTime.UtcNow.AddHours(1),
                EncryptedRefreshToken = service == "youtube" ? encryption.Encrypt("refresh-token") : null,
                Scopes = service == "youtube" ? "https://www.googleapis.com/auth/youtube" : null
            };
            db.ConnectedServiceAccounts.Add(connectionRow);
            await db.SaveChangesAsync();

            var wire = new Wire(responses);
            var http = new HttpClient(wire) { BaseAddress = new Uri("https://api.spotify.com") };
            var scopes = new SpotifyTestServiceScopeFactory(dbOptions);
            var store = new ProviderCatalogStore(scopes, TimeProvider.System);
            var matching = new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance);
            var reconciler = new PlaylistCanonicalReconciliationService(db);
            var options = Options.Create(new TrackMatchingOptions());
            IPlaylistSyncProvider provider;
            YouTubeService? youtube = null;
            if (service == "spotify")
            {
                var spotifyOptions = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
                var api = new SpotifyApiClient(http, spotifyOptions, new SpotifyRetryDelay());
                var tokens = new SpotifyTokenManager(db, api, encryption, TimeProvider.System, scopes);
                var catalogTokens = new SpotifyCatalogTokenProvider(api, spotifyOptions, TimeProvider.System, new SpotifyCatalogTokenCache());
                var acquisition = new ProviderCatalogAcquisition(store, api, catalogTokens, TimeProvider.System);
                provider = new SpotifyPlaylistSyncProvider(db, api, tokens, [], matching, reconciler, options, acquisition);
            }
            else
            {
                youtube = new YouTubeService(new ConfigurationBuilder().Build(), db, encryption, NullLogger<YouTubeService>.Instance,
                    (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
                    {
                        ApplicationName = "Cantaro capture tests", HttpClientFactory = wire,
                        DefaultExponentialBackOffPolicy = ExponentialBackOffPolicy.None
                    })), store);
                provider = new YouTubePlaylistSyncProvider(db, youtube, new TrackMatchQueue(db, TimeProvider.System), matching,
                    reconciler, options);
            }
            return new Fixture(connection, http, db, wire, provider, new PlatformAccountContext(user.Id, connectionRow.Id, AccountId), youtube);
        }

        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await Db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
