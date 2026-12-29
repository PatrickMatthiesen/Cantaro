using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Theory]
    [InlineData("spotify", 8)]
    [InlineData("youtube", 7)]
    public async Task ReimportMissingLink_OffersRecheckWithoutCreatingOrReattaching(string service, int accountId)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link(service, ["A"]);
        var link = scenario.Mapping(service);
        link.State = "missing";
        await scenario.SaveAsync();
        var baseline = link.BaselineJson;

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.Coordinator.ImportAsync(
            new(42, accountId, service + "-owner"), service, link.ServicePlaylistId, default));

        Assert.Equal("playlist_unavailable", error.Code);
        Assert.Contains("Check and sync", error.Message);
        var saved = await scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(link.Id, saved.Id);
        Assert.Equal("missing", saved.State);
        Assert.Equal(baseline, saved.BaselineJson);
        Assert.Equal(0, scenario.Provider(service).ReadCount);
        Assert.Equal(0, scenario.Writer(service).CreateCount);
    }

    [Theory]
    [InlineData("spotify", 8)]
    [InlineData("youtube", 7)]
    public async Task PlaylistArtwork_ImportAndRefreshStayBoundToTheLinkedAccount(string service, int accountId)
    {
        await using var scenario = await Scenario.CreateAsync([]);
        var provider = scenario.Provider(service);
        provider.ArtworkUrl = "https://images.example/import";
        var id = await scenario.Coordinator.ImportAsync(new(42, accountId, service + "-owner"), service, "remote", default);
        var library = new MusicLibraryQueryService(scenario.Db);
        async Task<MusicLibraryPlaylistServiceDto> ReadLink()
        {
            var result = await library.GetLibraryAsync(42, default);
            return Assert.Single(result.Playlists.Single(p => p.Id == id.ToString()).Services);
        }

        var imported = await ReadLink();
        Assert.Equal(PlatformPlaylistDto.AccountKey(accountId, service + "-owner"), imported.ArtworkAccountKey);
        Assert.Equal(service, imported.Service);
        Assert.Equal("remote", imported.ServicePlaylistId);
        Assert.Equal(provider.ArtworkUrl, imported.ArtworkUrl);
        Assert.DoesNotContain("images.example", scenario.Mapping(service).BaselineJson);
        provider.ArtworkUrl = "https://images.example/updated";
        await scenario.Coordinator.RunAsync(42, id, service, default);
        Assert.Equal(provider.ArtworkUrl, (await ReadLink()).ArtworkUrl);
        Assert.Equal(0, scenario.Writer(service).ReconcileCount);

        var account = await scenario.Db.ConnectedServiceAccounts.SingleAsync(a => a.Id == accountId);
        account.ExternalAccountId = "different-account";
        await scenario.SaveAsync();
        Assert.Null((await ReadLink()).ArtworkAccountKey);
        Assert.Null((await ReadLink()).ArtworkUrl);
        scenario.Mapping(service).State = "unlinked";
        await scenario.SaveAsync();
        Assert.Empty((await library.GetLibraryAsync(42, default)).Playlists.SelectMany(p => p.Services));
    }

    [Fact]
    public async Task UnchangedPlaylistDoesNotReadAgainAfterFreshnessCheck()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal(2, scenario.Provider("spotify").ReadCount);
    }

    [Fact]
    public async Task ChangedPlaylistStillReadsAfterWritingToVerifyResult()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("spotify", ["A"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(1, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal(3, scenario.Provider("spotify").ReadCount);
    }

    [Fact]
    public async Task ActiveReadMatchAndWrite_ReportRunningUntilSyncCompletes()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("spotify", []);
        var readWasRunning = false;
        var matchWasRunning = false;
        var writeWasRunning = false;
        scenario.Provider("spotify").AfterRead = count =>
        {
            if (count == 1) readWasRunning = scenario.Mapping("spotify").LastSyncStatus == "running";
        };
        scenario.Provider("spotify").OnResolve = (entry, _) =>
        {
            if (scenario.TrackName(entry.TrackId!.Value) == "B")
                matchWasRunning = scenario.Mapping("spotify").LastSyncStatus == "running"
                    && scenario.Mapping("spotify").MatchingProcessedCount == 1;
            return Task.FromResult<string?>(scenario.TrackName(entry.TrackId.Value));
        };
        scenario.Writer("spotify").OnReconcile = () =>
            writeWasRunning = scenario.Mapping("spotify").LastSyncStatus == "running";
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", CancellationToken.None);

        Assert.True(readWasRunning);
        Assert.True(matchWasRunning);
        Assert.True(writeWasRunning);
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Fact]
    public async Task CancelledMatching_ClearsRunningAndReleasesLease()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("spotify", []);
        using var cancellation = new CancellationTokenSource();
        scenario.Provider("spotify").OnResolve = (entry, ct) =>
        {
            if (scenario.TrackName(entry.TrackId!.Value) == "B")
            {
                cancellation.Cancel();
                throw new OperationCanceledException(ct);
            }
            return Task.FromResult<string?>("A");
        };
        await scenario.SaveAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scenario.Coordinator.RunAsync(
            42, scenario.Playlist.Id, "spotify", cancellation.Token));

        Assert.Equal("pending", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(1, scenario.Mapping("spotify").MatchingProcessedCount);
        Assert.Null(scenario.Playlist.SyncLeaseId);
    }

    [Fact]
    public async Task FullSyncRateLimit_FinishesHealthyServiceAndRetriesOnlyLimitedService()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", ["A"]);
        scenario.Link("youtube", ["A"]);
        scenario.Mapping("youtube").LastSyncStatus = "success";
        scenario.Provider("spotify").AfterRead = _ =>
            throw new PlatformApiException("spotify_rate_limited", "Wait", 429, TimeSpan.FromHours(3));
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Null(scenario.Mapping("youtube").LastSyncIssueCode);
        Assert.Null(scenario.Mapping("youtube").NextAttemptAt);
        Assert.Null(scenario.Mapping("youtube").LastError);
        Assert.Equal(0, scenario.Mapping("youtube").AttemptCount);
        Assert.Equal("rate_limited", scenario.Mapping("spotify").LastSyncStatus);
        Assert.True(scenario.Mapping("spotify").NextAttemptAt > DateTimeOffset.UtcNow.AddHours(2));
        Assert.True(scenario.Mapping("spotify").NextAttemptAt < scenario.Playlist.NextSyncAt);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    [Fact]
    public async Task SpotifyQuotaExceeded_IsSavedAsSeparateCooldownStatus()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", ["A"]);
        scenario.Provider("spotify").AfterRead = _ =>
            throw new PlatformApiException("spotify_quota_exceeded", "Quota reached", 429, TimeSpan.FromHours(3));
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal("quota_limited", scenario.Mapping("spotify").LastSyncStatus);
        Assert.True(scenario.Mapping("spotify").NextAttemptAt > DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(0, scenario.Mapping("spotify").AttemptCount);
    }

    [Fact]
    public async Task SpotifyQuotaExceededDuringCreate_RemainsDefiniteFailureAndKeepsRetryDeadline()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Writer("spotify").CreationFailure = new PlatformApiException(
            "spotify_quota_exceeded", "Quota reached", 429, TimeSpan.FromHours(3));

        await Assert.ThrowsAsync<PlatformApiException>(() =>
            scenario.Coordinator.CreateLinkAsync(42, scenario.Playlist.Id, "spotify", default));

        var mapping = scenario.Mapping("spotify");
        Assert.Equal("creation_failed", mapping.State);
        Assert.Equal("quota_limited", mapping.LastSyncStatus);
        Assert.True(mapping.NextAttemptAt > DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(0, mapping.AttemptCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimitedMatching_ResumesSavedNegativeResultsUnlessEvidenceChanges(bool evidenceChanged)
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("spotify", []);
        var calls = new List<string>();
        var limited = true;
        scenario.Provider("spotify").OnResolve = (entry, _) =>
        {
            var title = scenario.TrackName(entry.TrackId!.Value);
            calls.Add(title);
            if (title == "A") throw new PlatformApiException("no_match", "No match", 404);
            if (title == "B" && limited)
                throw new PlatformApiException("spotify_rate_limited", "Wait", 429, TimeSpan.FromMinutes(20));
            return Task.FromResult<string?>(title);
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal("rate_limited", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(1, scenario.Mapping("spotify").MatchingProcessedCount);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        Assert.NotNull(scenario.Mapping("spotify").MatchingProgressJson);

        limited = false;
        if (evidenceChanged)
            (await scenario.Db.Tracks.Include(track => track.ProviderItems).SingleAsync(track => track.Id == scenario.TrackId("A"))).Isrc = "USAAA2600001";
        scenario.Mapping("spotify").NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await scenario.SaveAsync();
        scenario.Db.ChangeTracker.Clear();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(evidenceChanged ? ["A", "B", "A", "B", "C"] : ["A", "B", "B", "C"], calls);
        Assert.Equal(["B", "C"], scenario.Provider("spotify").Items);
        Assert.Equal("partial", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(scenario.Provider("spotify").Items,
            PlaylistMatchingProgress.Read(scenario.Mapping("spotify").MatchingProgressJson).Values
                .Select(item => item.ExternalId).ToArray());
        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task MatchingProgress_CountsOwnedObservedIdentitiesBeforeAnEarlyRateLimit()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("spotify", []);
        foreach (var title in new[] { "B", "C" })
        {
            var trackId = scenario.TrackId(title);
            var observation = new TrackObservation {  InputKind = ObservationInputKind.Private,
                Id = Guid.NewGuid(), OwnerUserId = 42, TrackId = trackId, SourceType = "spotify", ExternalId = title,
                Title = title, MatchStatus = TrackMatchingStatuses.Matched
             };
            scenario.Db.TrackObservations.Add(observation);
            var entry = await scenario.Db.PlaylistEntries.SingleAsync(item => item.TrackId == trackId);
            entry.TrackObservation = observation;
            entry.TrackObservationId = observation.Id;
        }
        var calls = new List<Guid>();
        scenario.Provider("spotify").OnResolve = (entry, _) =>
        {
            calls.Add(entry.TrackId!.Value);
            throw new PlatformApiException("spotify_rate_limited", "Wait", 429, TimeSpan.FromMinutes(20));
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(2, scenario.Mapping("spotify").MatchingProcessedCount);
        Assert.Equal(3, scenario.Mapping("spotify").MatchingTotalCount);
        Assert.Equal("rate_limited", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal([scenario.TrackId("A")], calls);
    }

    [Fact]
    public async Task MatchingCheckpoint_SurvivesRemoteAdditionBeforeRetry()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("spotify", []);
        var calls = new List<string>();
        var limited = true;
        scenario.Provider("spotify").OnResolve = (entry, _) =>
        {
            var title = scenario.TrackName(entry.TrackId!.Value);
            calls.Add(title);
            if (title == "A") throw new PlatformApiException("no_match", "No match", 404);
            if (title == "B" && limited)
                throw new PlatformApiException("spotify_rate_limited", "Wait", 429, TimeSpan.FromMinutes(20));
            return Task.FromResult<string?>(title);
        };
        await scenario.SaveAsync();
        var originalEntries = await scenario.Db.PlaylistEntries.AsNoTracking()
            .ToDictionaryAsync(entry => entry.TrackId!.Value, entry => entry.Id);

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal("rate_limited", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(["A", "B"], calls);

        limited = false;
        scenario.AddTrack("D");
        scenario.Provider("spotify").Items = ["D"];
        scenario.Mapping("spotify").NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await scenario.SaveAsync();
        scenario.Db.ChangeTracker.Clear();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(["A", "B", "B", "C"], calls);
        Assert.Equal(["D", "A", "B", "C"], await scenario.CanonicalIdsAsync());
        var originalTrackIds = originalEntries.Keys.ToArray();
        var retainedEntries = await scenario.Db.PlaylistEntries.AsNoTracking()
            .Where(entry => entry.TrackId.HasValue && originalTrackIds.Contains(entry.TrackId.Value))
            .ToDictionaryAsync(entry => entry.TrackId!.Value, entry => entry.Id);
        foreach (var (trackId, entryId) in originalEntries)
            Assert.Equal(entryId, retainedEntries[trackId]);
        Assert.Equal("partial", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Fact]
    public async Task MatchingBatches_ContinueWithoutRepeatingSearchesOrWritingAnIncompleteBatch()
    {
        await using var scenario = await Scenario.CreateAsync([]);
        var titles = Enumerable.Range(0, 30).Select(index => $"Song{index}").ToArray();
        foreach (var (title, index) in titles.Select((title, index) => (title, index)))
            scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scenario.Playlist.UserId,
                Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id,
                TrackId = scenario.AddTrack(title), Position = index
            });
        scenario.Link("spotify", []);
        var calls = new List<string>();
        scenario.Provider("spotify").OnResolve = (entry, _) =>
        {
            var title = scenario.TrackName(entry.TrackId!.Value);
            calls.Add(title);
            return Task.FromResult<string?>(title);
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(25, calls.Count);
        Assert.Equal(25, scenario.Mapping("spotify").MatchingProcessedCount);
        Assert.Equal(30, scenario.Mapping("spotify").MatchingTotalCount);
        Assert.Equal("pending", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        scenario.Db.ChangeTracker.Clear();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(titles, calls);
        Assert.Equal(titles, scenario.Provider("spotify").Items);
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(scenario.Provider("spotify").Items,
            PlaylistMatchingProgress.Read(scenario.Mapping("spotify").MatchingProgressJson).Values
                .Select(item => item.ExternalId).ToArray());
    }

    [Fact]
    public async Task SpotifyMatching_SkipsYouTubeReferencesWithoutLookupInput()
    {
        await using var scenario = await Scenario.CreateAsync([]);
        var videoIds = Enumerable.Range(0, 26).Select(index => $"video-{index}").ToArray();
        foreach (var (videoId, position) in videoIds.Select((videoId, position) => (videoId, position)))
        {
            var observation = new TrackObservation
            {
                Id = Guid.NewGuid(),
                OwnerUserId = scenario.Playlist.UserId,
                SourceType = "youtube",
                ExternalId = videoId,
                InputKind = ObservationInputKind.Reference,
                MatchStatus = TrackMatchingStatuses.Pending
            };
            scenario.Db.PlaylistEntries.Add(new PlaylistEntry
            {
                Id = Guid.NewGuid(),
                OwnerUserId = scenario.Playlist.UserId,
                PlaylistId = scenario.Playlist.Id,
                TrackObservation = observation,
                TrackObservationId = observation.Id,
                Position = position
            });
        }

        var trackId = scenario.TrackId("A");
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(),
            OwnerUserId = scenario.Playlist.UserId,
            PlaylistId = scenario.Playlist.Id,
            TrackId = trackId,
            Position = videoIds.Length
        });
        scenario.Link("spotify", []);
        var spotify = scenario.Provider("spotify");
        var lookups = new List<Guid?>();
        spotify.OnResolve = (entry, _) =>
        {
            lookups.Add(entry.TrackId);
            return Task.FromResult(entry.TrackId == trackId ? "A" : null);
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(trackId, Assert.Single(lookups));
        var membership = await scenario.CanonicalIdsAsync();
        Assert.Equal([.. videoIds, "A"], membership);
        var link = scenario.Mapping("spotify");
        Assert.Equal(videoIds.Length, link.UnresolvedCount);
        Assert.Equal("partial", link.LastSyncStatus);
        Assert.Equal(1, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal("A", Assert.Single(spotify.Items));
        var baseline = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.Equal("A", Assert.Single(baseline!.Items).ExternalId);
    }

    [Theory]
    [InlineData("rate_limited")]
    [InlineData("quota_limited")]
    public async Task ManualSync_DoesNotBypassAnActiveCooldown(string status)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", []);
        var retryAt = DateTimeOffset.UtcNow.AddMinutes(20);
        scenario.Mapping("spotify").LastSyncStatus = status;
        scenario.Mapping("spotify").NextAttemptAt = retryAt;
        await scenario.SaveAsync();

        await scenario.Coordinator.QueueAsync(42, scenario.Playlist.Id, "spotify", default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        await scenario.Coordinator.QueueAsync(42, scenario.Playlist.Id, null, default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(retryAt, scenario.Mapping("spotify").NextAttemptAt);
        Assert.Equal(retryAt, scenario.Playlist.NextSyncAt);
        Assert.Equal(status, scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(0, scenario.Provider("spotify").ReadCount);
    }

    [Fact]
    public void DuplicateTrackRemoval_PreservesTheObservedOccurrence()
    {
        var trackId = Guid.NewGuid();
        var first = new PlaylistSyncItem(trackId, Guid.NewGuid(), "video-first", "youtube");
        var second = new PlaylistSyncItem(trackId, Guid.NewGuid(), "video-second", "youtube");

        var result = PlaylistSyncMerge.Merge([first, second], [first, second], [second], true);

        Assert.Equal("video-second", Assert.Single(result.Items).ExternalId);
    }

    [Fact]
    public async Task TwoPlatformSync_MergesSourceRemovalAndAdditionWithoutRestoringRemovedTrack()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        scenario.Provider("youtube").Items = ["A", "C"];
        scenario.Provider("spotify").Items = ["A", "B"];
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], scenario.Provider("spotify").Items);
        Assert.Equal(["A", "C"], scenario.Provider("youtube").Items);
        Assert.Equal(1, scenario.Writer("spotify").ReconcileCount);
    }

    [Fact]
    public async Task InitializeLinkCombine_PreservesRemoteOrderWithoutUnnecessaryWriteOnNextRun()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["C", "A", "B"]);
        var link = scenario.Mapping("youtube");
        link.State = "pending";
        link.InitialMode = "combine";
        link.BaselineJson = null;
        await scenario.SaveAsync();

        await scenario.Coordinator.InitializeLinkAsync(42, scenario.Playlist.Id, link.Id,
            "combine", CancellationToken.None);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal(["C", "A", "B"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["C", "A", "B"], scenario.Provider("youtube").Items);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    [Fact]
    public async Task UnresolvedSourceOccurrence_RemainsCanonicalWhileOtherPlatformExportsKnownSubset()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        var observation = new TrackObservation { OwnerUserId = scenario.Playlist.UserId, InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "X",
            Title = "Unmatched song", MatchStatus = TrackMatchingStatuses.Pending
         };
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scenario.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id,
            TrackObservationId = observation.Id, TrackObservation = observation, Position = 1
        });
        scenario.Provider("youtube").Observations["X"] = observation.Id;
        scenario.Link("youtube", ["A", "X"]);
        scenario.Link("spotify", ["A"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A", "X"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "X"], scenario.Provider("youtube").Items);
        Assert.Equal(["A"], scenario.Provider("spotify").Items);
        Assert.Equal(1, scenario.Mapping("spotify").UnresolvedCount);
        Assert.Equal("partial", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Fact]
    public async Task UnavailableVideos_DoNotBlockFanoutOrDeleteKnownTracks()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        scenario.Provider("youtube").Items = ["A", "B", "hidden", "C"];
        scenario.Provider("youtube").Unavailable.UnionWith(["B", "hidden"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "B", "C"], scenario.Provider("spotify").Items);
        Assert.Contains("hidden", scenario.Provider("youtube").Items);
        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Fact]
    public async Task UnavailableVideos_DoNotBlockWritingReadableAdditions()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Provider("youtube").Items = ["A", "hidden", "B"];
        scenario.Provider("youtube").Unavailable.UnionWith(["B", "hidden"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], scenario.Provider("youtube").Items.Where(id => !scenario.Provider("youtube").Unavailable.Contains(id)));
        Assert.Contains("hidden", scenario.Provider("youtube").Items);
        Assert.Contains("B", scenario.Provider("youtube").Items);
        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal(1, scenario.Writer("youtube").ReconcileCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnavailableVideo_KeepsAcknowledgedOccurrenceWhileOtherChangesSync(bool hasCanonicalTrack)
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        var added = scenario.AddTrack("D");
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = 42,
            PlaylistId = scenario.Playlist.Id, TrackId = added, Position = 3 });
        scenario.Link("youtube", ["A", "B", "C"]);
        scenario.Link("spotify", ["A", "B", "C"]);
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        var entry = await scenario.Db.PlaylistEntries.SingleAsync(item => item.TrackId == scenario.TrackId("B"));
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        var acknowledged = baseline.Items[1] with { DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
        baseline.Items[1] = acknowledged;
        link.BaselineJson = baseline.Serialize();
        var observation = new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 42, SourceType = "youtube",
            ExternalId = "B", InputKind = ObservationInputKind.Private, Title = "Current source",
            TrackId = hasCanonicalTrack ? scenario.TrackId("C") : null, MatchStatus = TrackMatchingStatuses.Pending };
        scenario.Db.TrackObservations.Add(observation);
        youtube.UnavailableIdentities["B"] = (observation.TrackId, observation.Id);
        youtube.Items = ["A", "B"];
        youtube.Unavailable.Add("B");
        var lookups = new List<Guid>();
        youtube.OnResolve = (item, _) =>
        {
            lookups.Add(item.Id);
            return Task.FromResult<string?>(item.Id == entry.Id ? "C" : null);
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "B", "D"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "B", "D"], scenario.Provider("spotify").Items);
        Assert.Equal(["A", "D"], scenario.Writer("youtube").Requested);
        Assert.Single(youtube.Items, id => id == "B");
        Assert.DoesNotContain(entry.Id, lookups);
        Assert.False(PlaylistMatchingProgress.Read(link.MatchingProgressJson).ContainsKey(entry.Id));
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync(attempt =>
            attempt.Service == "youtube" && attempt.ExternalTrackId == "B"));
        var accepted = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.Equal(acknowledged, Assert.Single(accepted!.Items, item => item.ExternalId == "B"));
        Assert.Equal("success", link.LastSyncStatus);

        youtube.Items = ["A", "B", "D"];
        youtube.Unavailable.Clear();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "B", "D"], await scenario.CanonicalIdsAsync());
        Assert.Equal(entry.Id, (await scenario.Db.PlaylistEntries.SingleAsync(item => item.TrackId == scenario.TrackId("B"))).Id);
        Assert.Equal(["A", "B", "D"], youtube.Items);
        Assert.Equal(1, scenario.Writer("youtube").ReconcileCount);

        youtube.Items.Remove("B");
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "D"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "D"], scenario.Provider("spotify").Items);
    }

    [Fact]
    public async Task UnavailableVideo_SkipsManualResolutionWhenTheBoundEntryChangesIdentity()
    {
        await using var scenario = await Scenario.CreateAsync(["B"]);
        scenario.Link("youtube", ["B"]);
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        var entry = await scenario.Db.PlaylistEntries.Include(item => item.Track).SingleAsync();
        var acknowledged = youtube.SyncItem("B") with { DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
        link.BaselineJson = new PlaylistSyncBaseline([acknowledged]).Serialize();
        entry.TrackId = scenario.TrackId("C");
        await scenario.SaveAsync();
        var manual = PlaylistMatchingProgress.Create(link, entry, "C", manualConfirmation: true);
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new() { [entry.Id] = manual });
        youtube.Unavailable.Add("B");
        youtube.OnResolve = (_, _) => throw new InvalidOperationException("The unavailable entry was resolved.");
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["B"], youtube.Items);
        var accepted = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.Equal(acknowledged, Assert.Single(accepted!.Items));
        Assert.Equal(manual, PlaylistMatchingProgress.Read(link.MatchingProgressJson)[entry.Id]);
        Assert.Empty(await scenario.Db.PlaylistExportAttempts.ToListAsync());
        Assert.Equal("success", link.LastSyncStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpaqueUnavailableVideo_DefersInferredRemovalWithoutBlockingAdditions(bool hasReportedTrack)
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["A", "!unavailable:hidden", "C"];
        youtube.Unavailable.Add("!unavailable:hidden");
        if (hasReportedTrack) youtube.UnavailableIdentities["!unavailable:hidden"] = (scenario.TrackId("C"), null);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "C", "B"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C", "B"], scenario.Provider("spotify").Items);
        Assert.Equal(["A", "!unavailable:hidden", "C"], youtube.Items);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);

        youtube.Items = ["A", "C"];
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], scenario.Provider("spotify").Items);
    }

    [Fact]
    public async Task RemovingKnownUnavailableTrackElsewhere_DoesNotRestoreItOnNextSync()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        scenario.Provider("youtube").Unavailable.Add("B");
        scenario.Provider("spotify").Items = ["A"];
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A"], scenario.Provider("spotify").Items);
        Assert.Contains("B", scenario.Provider("youtube").Items);
        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
    }

    [Fact]
    public async Task MarkedNotMusic_KeepsObservedOccurrenceAndSkipsOutboundMatching()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        var excluded = new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 42,
            InputKind = ObservationInputKind.Private, SourceType = "youtube", ExternalId = "clip",
            Title = "Non-music item", MatchStatus = TrackMatchingStatuses.NotMusic };
        scenario.Provider("youtube").Observations.Add("clip", excluded.Id);
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id,
            OwnerUserId = 42, Position = 1, TrackObservationId = excluded.Id, TrackObservation = excluded });
        scenario.Link("youtube", ["clip"]);
        scenario.Link("spotify", ["A"]);
        scenario.Provider("spotify").OnResolve = (_, _) => throw new InvalidOperationException("No search expected.");
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(["A", "clip"], scenario.Provider("youtube").Items);
        Assert.Equal(["A"], scenario.Provider("spotify").Items);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync(attempt => attempt.ExternalTrackId == "clip"));
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Theory]
    [InlineData(false, "rejected")]
    [InlineData(true, "rejected")]
    [InlineData(false, "conflicted")]
    [InlineData(true, "conflicted")]
    [InlineData(false, "assigned-elsewhere")]
    [InlineData(true, "assigned-elsewhere")]
    public async Task RestrictedCheckpoint_DoesNotAuthorizeAnExport(bool alreadyPresent, string restriction)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", alreadyPresent ? ["A"] : []);
        await scenario.CheckpointMatchAsync("spotify", "A");
        AddDestinationRestriction(scenario, restriction);
        await scenario.SaveAsync();
        var searches = 0;
        var provider = scenario.Provider("spotify");
        provider.OnResolve = (_, _) =>
        {
            searches++;
            throw new PlatformApiException("no_match", "No match", 404);
        };

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(alreadyPresent ? ["A"] : Array.Empty<string>(), provider.Items);
        Assert.Equal(alreadyPresent ? 0 : 1, searches);
        Assert.Equal(alreadyPresent ? "success" : "partial", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Null(scenario.Mapping("spotify").MatchingProgressJson);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        Assert.Empty(await scenario.Db.PlaylistExportAttempts.ToListAsync());
    }

    [Theory]
    [InlineData("rejected", true)]
    [InlineData("conflicted", true)]
    [InlineData("assigned-elsewhere", true)]
    [InlineData("conflicted", false)]
    [InlineData("assigned-elsewhere", false)]
    public async Task DestinationRestrictedDuringFinalRead_AbortsBeforeExport(string restriction, bool checkpointed)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", []);
        if (checkpointed) await scenario.CheckpointMatchAsync("spotify", "A");
        scenario.Db.TrackObservations.AddRange(
            new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 43,
                SourceType = "spotify", ExternalId = "A", MatchStatus = TrackMatchingStatuses.NotMusic },
            new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 42,
                SourceType = "youtube", ExternalId = "A", MatchStatus = TrackMatchingStatuses.NotMusic });
        await scenario.SaveAsync();
        var provider = scenario.Provider("spotify");
        provider.OnResolve = (_, _) => checkpointed
            ? throw new InvalidOperationException("No search expected.") : Task.FromResult<string?>("A");
        provider.AfterRead = count =>
        {
            if (count != 2) return;
            AddDestinationRestriction(scenario, restriction);
            scenario.Db.SaveChanges();
        };

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(2, provider.ReadCount);
        Assert.Empty(provider.Items);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        var link = scenario.Mapping("spotify");
        Assert.Equal("error", link.LastSyncStatus);
        Assert.NotNull(link.NextAttemptAt);
        Assert.Null(link.PendingWriteJson);
        Assert.Null(link.MatchingProgressJson);
        Assert.Empty(await scenario.Db.PlaylistExportAttempts.ToListAsync());
    }

    [Fact]
    public async Task AcknowledgedDestinationConflictDuringFinalRead_PreservesOccurrenceAndWritesOtherAddition()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", ["A"]);
        await scenario.CheckpointMatchAsync("spotify", "A");
        var link = scenario.Mapping("spotify");
        var acknowledged = await scenario.Db.PlaylistEntries.SingleAsync();
        var provider = scenario.Provider("spotify");
        link.BaselineJson = new PlaylistSyncBaseline([provider.SyncItem("A") with
            { DestinationBinding = PlaylistDestinationBinding.From(link, acknowledged) }]).Serialize();
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = 42, PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.TrackId("B"), Position = 1
        });
        await scenario.SaveAsync();
        provider.AfterRead = count =>
        {
            if (count != 2) return;
            AddDestinationRestriction(scenario, "conflicted");
            scenario.Db.SaveChanges();
        };

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.True(link.LastSyncStatus == "success", link.LastError);
        Assert.Equal(["A", "B"], provider.Items);
        Assert.Equal(1, scenario.Writer("spotify").ReconcileCount);
        Assert.DoesNotContain(acknowledged.Id, PlaylistMatchingProgress.Read(link.MatchingProgressJson).Keys);
        Assert.Equal("B", (await scenario.Db.PlaylistExportAttempts.SingleAsync()).ExternalTrackId);
    }

    private static void AddDestinationRestriction(Scenario scenario, string restriction)
    {
        if (restriction == "rejected")
        {
            scenario.Db.TrackObservations.Add(new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 42,
                SourceType = "spotify", ExternalId = "A", MatchStatus = TrackMatchingStatuses.NotMusic });
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "A", FactsJson = """{"Title":"Song"}""",
            VerificationMethod = CatalogVerificationMethods.SpotifyApplication, VisibilityState = CatalogVisibility.Public,
            VerifiedAt = now.AddMinutes(-1), RevalidateAfter = now.AddHours(1), Revision = 1
        };
        scenario.Db.ProviderCatalogItems.Add(CatalogFixture.Associate(item, scenario.TrackId("C"),
            restriction == "conflicted" ? RecordingAssociationState.Conflicted : RecordingAssociationState.Verified,
            item.Revision));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task PrivateObservationCheckpoint_RevalidatesCandidateAndKeepsManualMatch(
        bool manual, bool currentCandidate)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", []);
        var entry = await scenario.Db.PlaylistEntries.SingleAsync();
        var observation = new TrackObservation { Id = Guid.NewGuid(), OwnerUserId = 42,
            InputKind = ObservationInputKind.Private, SourceType = "youtube", ExternalId = "video",
            Title = "Song", Artist = "Artist", DurationSeconds = 180, TrackId = entry.TrackId,
            MatchStatus = TrackMatchingStatuses.Matched };
        var catalog = new ProviderCatalogItem { Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = "A",
            TrackId = entry.TrackId, FactsJson = "{}", Revision = 2 };
        CatalogFixture.Verify(catalog, new ProviderCatalogFacts { Title = "Song", Artist = "Artist", DurationSeconds = 180 });
        var candidate = new TrackResolutionCandidate { Id = Guid.NewGuid(), TrackObservationId = observation.Id,
            CandidateSource = "spotify", ExternalId = "A", ProviderCatalogItem = catalog,
            ProviderCatalogRevision = currentCandidate ? catalog.Revision : catalog.Revision - 1, IsAccepted = true };
        observation.AcceptedCandidateId = candidate.Id;
        ObservationInput.RecordMatch(observation, new(manual ? ObservationMatchKind.Manual : ObservationMatchKind.Candidate));
        entry.TrackObservation = observation;
        scenario.Db.TrackResolutionCandidates.Add(candidate);
        await scenario.SaveAsync();
        await scenario.CheckpointMatchAsync("spotify", "A");
        var provider = scenario.Provider("spotify");
        provider.OnResolve = (_, _) => throw new InvalidOperationException("No search expected.");

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        var shouldExport = manual || currentCandidate;
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Equal(shouldExport ? ["A"] : Array.Empty<string>(), provider.Items);
        Assert.Equal(shouldExport ? 1 : 0, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal(shouldExport, await scenario.Db.PlaylistExportAttempts.AnyAsync());
    }

    [Fact]
    public async Task IncompleteSourceRead_DoesNotTreatMissingItemsAsDeletions()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        scenario.Link("spotify", ["A", "B"]);
        scenario.Provider("youtube").Items = ["A"];
        scenario.Provider("youtube").IsComplete = false;
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A", "B"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "B"], scenario.Provider("spotify").Items);
        Assert.Equal("error", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
    }

    [Fact]
    public async Task DailyFanout_ExportsLocalAdditionsOnlyToTheCompleteSource()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "C"]);
        scenario.Link("youtube", ["A"]);
        scenario.Link("spotify", ["A"]);
        scenario.Provider("youtube").IsComplete = false;
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], scenario.Provider("spotify").Items);
        Assert.Equal(1, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal(["A"], scenario.Provider("youtube").Items);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.NotNull(scenario.Mapping("youtube").NextAttemptAt);
        Assert.True(scenario.Mapping("youtube").NextAttemptAt < scenario.Playlist.NextSyncAt);
        Assert.Equal("success", scenario.Mapping("spotify").LastSyncStatus);
        Assert.Null(scenario.Mapping("spotify").LastSyncIssueCode);
    }

    [Fact]
    public async Task ChangedAccount_DoesNotReadOrWriteFormerOwnersPlaylist()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        var account = await scenario.Db.ConnectedServiceAccounts.SingleAsync(item => item.Service == "youtube");
        account.ExternalAccountId = "different-channel";
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal(0, scenario.Provider("youtube").ReadCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Equal("youtube-owner", scenario.Mapping("youtube").ExternalAccountId);
        Assert.Equal(["A"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task ExternalNameRevertedToBaseline_ClearsStaleRenameProposal()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        await scenario.SaveAsync();
        var provider = scenario.Provider("youtube");

        provider.Name = "External edit";
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None, readOnly: true);
        Assert.Equal("External edit", scenario.Mapping("youtube").PendingName);

        provider.Name = "Road songs";
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None, readOnly: true);

        Assert.Null(scenario.Mapping("youtube").PendingName);
        Assert.Equal("Road songs", scenario.Mapping("youtube").BaselineName);
    }

    [Fact]
    public async Task NewExternalName_CancelsPreviouslyApprovedRenameBeforeWrite()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        scenario.Mapping("youtube").DesiredName = "Approved name";
        await scenario.SaveAsync();
        var provider = scenario.Provider("youtube");
        provider.Name = "Later external edit";

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        Assert.Null(scenario.Mapping("youtube").DesiredName);
        Assert.Equal("Later external edit", scenario.Mapping("youtube").PendingName);
        Assert.Equal("Later external edit", provider.Name);
        Assert.Equal(0, provider.RenameCount);
    }

    [Fact]
    public async Task NameChangedDuringTrackWrite_RemainsProposedAcrossSyncs()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B"]);
        scenario.Link("youtube", ["A"]);
        var link = scenario.Mapping("youtube");
        link.DesiredName = "Approved name";
        var provider = scenario.Provider("youtube");
        scenario.Writer("youtube").OnReconcile = () => provider.Name = "Later external edit";
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal("Road songs", link.BaselineName);
        Assert.Equal("Later external edit", link.PendingName);
        Assert.Null(link.DesiredName);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(0, provider.RenameCount);
    }

    [Fact]
    public async Task FailedRenameWithoutTrackChanges_DoesNotLeaveTrackWriteIntent()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        var link = scenario.Mapping("youtube");
        link.DesiredName = "Approved name";
        scenario.Provider("youtube").RenameFailure = new PlatformApiException("provider_unavailable", "Rename unavailable.", 503);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal("error", link.LastSyncStatus);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Equal("Road songs", scenario.Provider("youtube").ExpectedName);
    }

    [Fact]
    public async Task RemoteDriftBeforeWrite_AbortsMutationAndQueuesRetry()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "C"]);
        scenario.Link("spotify", ["A"]);
        var provider = scenario.Provider("spotify");
        provider.AfterRead = count => { if (count == 2) provider.Items = ["A", "B"]; };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", CancellationToken.None);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "B"], provider.Items);
        Assert.Equal(0, scenario.Writer("spotify").ReconcileCount);
        Assert.Equal("error", scenario.Mapping("spotify").LastSyncStatus);
        Assert.NotNull(scenario.Mapping("spotify").NextAttemptAt);
    }

    [Fact]
    public async Task MissingCounterpart_IsCreatedOnceAndLinkedToSameCanonicalPlaylist()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        Assert.Equal(1, scenario.Writer("spotify").CreateCount);
        Assert.Equal(["A"], scenario.Provider("youtube").Items);
        Assert.Equal(["A"], scenario.Provider("spotify").Items);
        Assert.Equal(2, await scenario.Db.ServicePlaylistMappings.CountAsync());
        Assert.All(await scenario.Db.ServicePlaylistMappings.ToListAsync(),
            mapping => Assert.Equal(scenario.Playlist.Id, mapping.PlaylistId));
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 1)]
    public async Task AutomaticCreationRetriesOnlyDueUnwrittenFailures(bool hasReceipt, bool retryDue, int creates)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", []);
        var link = scenario.Mapping("spotify");
        link.State = "creation_failed";
        link.LastSyncStatus = "error";
        link.NextAttemptAt = retryDue ? DateTimeOffset.UtcNow.AddMinutes(-1) : null;
        if (!hasReceipt)
        {
            link.ServicePlaylistId = $"pending:{Guid.NewGuid():N}";
            link.BaselineJson = null;
        }
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, default);

        Assert.Equal(creates, scenario.Writer("spotify").CreateCount);
        if (creates == 0) Assert.Equal("creation_failed", scenario.Mapping("spotify").State);
    }

    [Fact]
    public async Task AmbiguousCreate_KeepsReservationAndNeverAutomaticallyCreatesAgain()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        var spotify = await scenario.Db.ConnectedServiceAccounts.SingleAsync(item => item.Service == "spotify");
        spotify.ConnectionState = "disconnected";
        scenario.Writer("youtube").CreationFailure = new PlatformApiException(
            "youtube_playlist_creation_unknown", "The create response was lost.", 409);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, null, CancellationToken.None);

        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        var link = scenario.Mapping("youtube");
        Assert.Equal("creation_uncertain", link.State);
        Assert.StartsWith("pending:", link.ServicePlaylistId, StringComparison.Ordinal);
        await Assert.ThrowsAsync<PlatformApiException>(() => scenario.Coordinator.CreateLinkAsync(
            42, scenario.Playlist.Id, "youtube", CancellationToken.None));
        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
    }

    [Theory]
    [InlineData("cantaro", "C,E,A,B")]
    [InlineData("platform", "B,E,A,C")]
    public async Task ResolveOrder_KeepsIndependentAdditionForBothChoices(string use, string expected)
    {
        await using var scenario = await Scenario.CreateAsync(["C", "A", "B"]);
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scenario.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.AddTrack("E"), Position = 1
        });
        // Shift the existing entries to leave a slot for E.
        var entries = await scenario.Db.PlaylistEntries.OrderBy(item => item.Position).ToListAsync();
        foreach (var entry in entries.Where(item => item.TrackId != scenario.TrackId("E") && item.Position >= 1))
            entry.Position++;
        scenario.Link("spotify", ["A", "B", "C"]);
        scenario.Provider("spotify").Items = ["B", "A", "C"];
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", CancellationToken.None);
        Assert.Equal("order_conflict", scenario.Mapping("spotify").LastSyncStatus);
        await scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id,
            scenario.Mapping("spotify").Id, use, CancellationToken.None);

        Assert.Equal(expected.Split(','), await scenario.CanonicalIdsAsync());
    }

    [Theory]
    [InlineData("cantaro", "C,A,B")]
    [InlineData("platform", "B,A,C")]
    public async Task OrderConflict_AcknowledgesMembershipWithoutRestoringLaterRemoval(string use, string expected)
    {
        await using var scenario = await Scenario.CreateAsync(["C", "A", "B"]);
        scenario.AddTrack("D");
        scenario.Link("spotify", ["A", "B", "C"]);
        scenario.Link("youtube", ["C", "A", "B", "D"]);
        var spotify = scenario.Provider("spotify");
        spotify.Items = ["B", "A", "C", "D"];
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        var link = scenario.Mapping("spotify");
        Assert.Contains("D", await scenario.CanonicalIdsAsync());
        Assert.Equal("order_conflict", link.LastSyncStatus);
        var baseline = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.Contains(baseline!.Items, item => item.ExternalId == "D");

        scenario.Provider("youtube").Items = ["C", "A", "B"];
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal("order_conflict", link.LastSyncStatus);
        Assert.DoesNotContain("D", await scenario.CanonicalIdsAsync());

        await scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, link.Id, use, default);
        Assert.Equal(expected.Split(','), await scenario.CanonicalIdsAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Scheduler_GlobalDisableStopsDueWorkButAutomaticDisableAllowsLinkRetry(
        bool enabled, bool expectedProcessed)
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        scenario.Mapping("youtube").NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        scenario.Playlist.SyncEnabled = false;
        await scenario.SaveAsync();
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled, automaticEnabled: false);

        var processed = await scheduler.ProcessNextAsync(CancellationToken.None);

        Assert.Equal(expectedProcessed, processed);
        Assert.Equal(expectedProcessed, scenario.Provider("youtube").ReadCount > 0);
    }

    [Fact]
    public async Task Scheduler_DailyDueTimeAdvancesAfterRunAndDoesNotRepeatImmediately()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        scenario.Playlist.NextSyncAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await scenario.SaveAsync();
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: true);

        Assert.True(await scheduler.ProcessNextAsync(CancellationToken.None));
        Assert.True(scenario.Playlist.NextSyncAt > DateTimeOffset.UtcNow);
        Assert.False(await scheduler.ProcessNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LegacyYouTubeRetry_MergesIndependentAdditionsAndRebuildsTheWriteFromCurrentEntries()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        scenario.AddTrack("D");
        scenario.AddTrack("E");
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        youtube.Items = ["D", "A", "B", "E"];
        youtube.Unavailable.Add("B");
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["D", "A", "B", "E", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["D", "A", "E", "C"], scenario.Writer("youtube").Requested);
        Assert.Equal(["D", "A", "E", "C", "B"], youtube.Items);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Null(link.PendingWriteJson);
        var acknowledged = (await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default))!.Items;
        Assert.Contains(acknowledged, item => item.ExternalId == "B" && item.TrackId == scenario.TrackId("B"));
        Assert.DoesNotContain(acknowledged, item => item.ExternalId == "planned");
    }

    [Fact]
    public async Task LegacyYouTubeRetry_PreservesLocalEntriesAfterRematchingAndAnAdditionWithAnExistingTrack()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        var originalEntries = await ReadEntriesAsync();
        // B now matches C, and the independent addition matches the old B.
        scenario.AliasTrack("added", "B");
        scenario.AliasTrack("B", "C");
        youtube.Items = ["A", "added", "B"];
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(originalEntries, await ReadEntriesAsync());
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Null(link.PendingWriteJson);
        var baseline = (await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default))!;
        Assert.False(baseline.OrderConflict);
        Assert.Equal(["A", "added", "B"], baseline.Items.Select(item => item.ExternalId));

        Task<List<(Guid Id, Guid? TrackId)>> ReadEntriesAsync() => scenario.Db.PlaylistEntries.AsNoTracking()
            .OrderBy(item => item.Position).Select(item => new ValueTuple<Guid, Guid?>(item.Id, item.TrackId)).ToListAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyYouTubeRetry_RejectsDuplicateTargetsAcrossRetries(bool observedVideo)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        scenario.AddTrack("D");
        if (!observedVideo)
            scenario.Db.PlaylistEntries.Add(new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = 42, PlaylistId = scenario.Playlist.Id,
                TrackId = scenario.AddTrack("E"), Position = 3
            });
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["D", "A", "B"];
        youtube.OnResolve = (_, _) => Task.FromResult<string?>(observedVideo ? "A" : "X");
        await scenario.SaveAsync();

        var link = scenario.Mapping("youtube");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            link.NextAttemptAt = null;
            await scenario.SaveAsync();
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
            Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
            Assert.Equal(["D", "A", "B"], youtube.Items);
            Assert.Equal("error", link.LastSyncStatus);
            Assert.Equal(YouTubeRecoveryMode.KeepOrder, PlaylistSyncBaseline.Parse(link.BaselineJson)!.YouTubeRecovery);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyYouTubeRetry_RemembersLocalOrderBeforeVerification(bool readOnly)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["C", "A", "B"];
        youtube.AfterRead = count =>
        {
            if (count == 2) youtube.Items = ["C", "B", "A"];
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default, readOnly);
        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(YouTubeRecoveryMode.KeepOrder, PlaylistSyncBaseline.Parse(scenario.Mapping("youtube").BaselineJson)!.YouTubeRecovery);

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal(["C", "B", "A"], await scenario.CanonicalIdsAsync());
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    [Fact]
    public async Task LegacyYouTubeRetry_DefersNewLocalMoveUntilRecoveryFinishes()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["C", "A", "B"];
        await scenario.SaveAsync();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default, readOnly: true);

        await MoveYouTubeTrackBToFrontAsync(scenario);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal(["C", "A", "B"], youtube.Items);
        Assert.Equal(["B", "A", "C"], await scenario.CanonicalIdsAsync());

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal(["B", "A", "C"], youtube.Items);
        Assert.Equal(1, scenario.Writer("youtube").ReconcileCount);
    }

    [Theory]
    [InlineData("cantaro", "E,D,A,B,C", false, 1)]
    [InlineData("platform", "E,C,A,B,D", false, 0)]
    [InlineData("platform", "E,C,A,B,D", true, 0)]
    public async Task LegacyYouTubeRetry_LeavesCompetingSurvivorReordersForOrderResolution(
        string use, string expected, bool unavailable, int writes)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = 42, PlaylistId = scenario.Playlist.Id,
            Position = -1, TrackId = scenario.AddTrack("D")
        });
        scenario.AddTrack("E");
        youtube.Items = ["A", "B", "C", "D"];
        SeedYouTubeRecoveryBaseline(scenario, orderConflict: false);
        youtube.Items = ["E", "C", "A", "B", "D"];
        if (unavailable) youtube.Unavailable.Add("B");
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["E", "D", "A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["E", "C", "A", "B", "D"], youtube.Items);
        Assert.Equal(0, writer.ReconcileCount);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal("order_conflict", link.LastSyncStatus);
        Assert.True(PlaylistSyncBaseline.Parse(link.BaselineJson)!.OrderConflict);

        await scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, link.Id, use, default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal(expected.Split(','), await scenario.CanonicalIdsAsync());
        Assert.Equal(expected.Split(','), youtube.Items);
        Assert.Equal(writes, writer.ReconcileCount);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(YouTubeRecoveryMode.None, PlaylistSyncBaseline.Parse(link.BaselineJson)!.YouTubeRecovery);
    }

    [Theory]
    [InlineData("aligned", "success", false)]
    [InlineData("unavailable position differs", "order_conflict", true)]
    [InlineData("pending write", "order_conflict", true)]
    [InlineData("ambiguous write", "error", true)]
    public async Task LegacyYouTubeRetry_ClearsPersistedOrderConflictOnlyWhenFullyAlignedAndSettled(
        string state, string expectedStatus, bool expectedConflict)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        youtube.Items = state == "unavailable position differs" ? ["A", "C", "B"] : ["A", "B", "C"];
        youtube.Unavailable.Add("B");
        youtube.UnavailableIdentities["B"] = (null, null);
        SeedYouTubeRecoveryBaseline(scenario, orderConflict: true);
        if (state is "pending write" or "ambiguous write")
        {
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
            var unavailable = state == "pending write" ? new[] { "B" } : [];
            link.PendingWriteJson = (baseline with
            {
                TrackWrite = new(["A", "C"], ["A", "C", "planned"], unavailable)
            }).Serialize();
        }
        await scenario.SaveAsync();
        var before = await ReadRecoveryEntriesAsync(scenario);
        var remote = youtube.Items.ToArray();
        var pending = link.PendingWriteJson;
        var acknowledged = link.BaselineJson;

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(expectedStatus, link.LastSyncStatus);
        Assert.Equal(expectedConflict, PlaylistSyncBaseline.Parse(link.BaselineJson)!.OrderConflict);
        Assert.Equal(remote, youtube.Items);
        Assert.Equal(before, await ReadRecoveryEntriesAsync(scenario));
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        if (state == "ambiguous write")
        {
            Assert.Equal(pending, link.PendingWriteJson);
            Assert.Equal(acknowledged, link.BaselineJson);
        }
    }

    [Fact]
    public async Task LegacyYouTubeRetry_UnavailablePositionAloneDoesNotRequireAnOrderChoice()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["A", "C", "B"];
        youtube.Unavailable.Add("B");
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    [Fact]
    public async Task LegacyYouTubeRetry_RetriesDeferredLookupsAfterVerification()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["A", "B", "C"];
        var source = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = 42, SourceType = "spotify", ExternalId = "local",
            Title = "Local song", Artist = "Local artist", InputKind = ObservationInputKind.Private,
            MatchStatus = TrackMatchingStatuses.Pending
        };
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            OwnerUserId = 42, PlaylistId = scenario.Playlist.Id, Id = Guid.NewGuid(), Position = 3,
            TrackObservation = source, SourceService = "spotify"
        });
        var attempts = 0;
        youtube.OnResolve = (entry, _) =>
        {
            if (entry.TrackObservationId == source.Id) attempts++;
            return Task.FromResult<string?>(null);
        };
        await scenario.SaveAsync();
        for (var run = 0; run < 3; run++)
        {
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
            Assert.Equal("partial", scenario.Mapping("youtube").LastSyncStatus);
            Assert.Equal(run, attempts);
        }
    }

    [Fact]
    public async Task LegacyYouTubeRetry_DoesNotNormalizeExistingDuplicatesDuringRead()
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry
        {
            OwnerUserId = 42, Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id,
            TrackId = scenario.TrackId("B"), Position = 3
        });
        scenario.Provider("youtube").Items = ["A", "B", "C"];
        await scenario.SaveAsync();
        var before = await scenario.Db.PlaylistEntries.OrderBy(e => e.Position).Select(e => e.Id).ToListAsync();
        var pending = scenario.Mapping("youtube").PendingWriteJson;

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default, readOnly: true));
        Assert.Equal("interrupted_playlist_write", error.Code);
        Assert.Equal(before, await scenario.Db.PlaylistEntries.OrderBy(e => e.Position).Select(e => e.Id).ToListAsync());
        Assert.Equal(pending, scenario.Mapping("youtube").PendingWriteJson);
        Assert.Equal("error", scenario.Mapping("youtube").LastSyncStatus);
    }

    [Theory]
    [InlineData("cantaro", "rematch")]
    [InlineData("platform", "rematch")]
    [InlineData(null, "rematch")]
    [InlineData("platform", "duplicates")]
    [InlineData("cantaro", "direction")]
    [InlineData("platform", "duplicate slot")]
    public async Task LegacyYouTubeRetry_ProtectsLocalEntriesWhenRecoveryConditionsChange(string? use, string change)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        youtube.Items = ["C", "A", "B"];
        SeedYouTubeRecoveryBaseline(scenario, orderConflict: true);
        await scenario.SaveAsync();

        var before = await LocalEntriesAsync();
        var baseline = link.BaselineJson;
        if (change == "duplicates") scenario.Playlist.AllowDuplicateTracks = true;
        else if (change == "duplicate slot") youtube.GetRemoteItemId = _ => "same";
        else if (change == "direction") link.SyncMode = "from_cantaro";
        else
        {
            scenario.AddTrack("D");
            scenario.AliasTrack("A", "D");
        }
        await scenario.SaveAsync();
        if (use is null)
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        else
            await Assert.ThrowsAsync<PlatformApiException>(() =>
                scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, link.Id, use, default));

        Assert.Equal(before, await LocalEntriesAsync());
        Assert.Equal(baseline, link.BaselineJson);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Equal(["C", "A", "B"], youtube.Items);
        Task<List<(Guid Id, Guid? TrackId)>> LocalEntriesAsync() => scenario.Db.PlaylistEntries.AsNoTracking()
            .OrderBy(item => item.Position).Select(item => new ValueTuple<Guid, Guid?>(item.Id, item.TrackId)).ToListAsync();
    }

    [Theory]
    [InlineData("deletion")]
    [InlineData("missing rematch")]
    [InlineData("reorder")]
    [InlineData("duplicate video")]
    [InlineData("duplicate recording")]
    [InlineData("duplicate slot")]
    [InlineData("missing slot")]
    [InlineData("synthetic slot")]
    [InlineData("opaque slot")]
    [InlineData("unknown unavailable video")]
    [InlineData("pending addition present")]
    [InlineData("missing corroboration")]
    [InlineData("changed corroboration")]
    [InlineData("duplicate pending receipt")]
    [InlineData("modern baseline")]
    [InlineData("modern pending write")]
    [InlineData("revisioned pending write")]
    [InlineData("allows duplicates")]
    [InlineData("outbound only")]
    public async Task LegacyYouTubeRetry_PreservesInterruptedWriteEvidenceWhenTheReadIsAmbiguous(string change)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        scenario.AddTrack("D");
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        var pending = PlaylistSyncBaseline.Parse(link.PendingWriteJson)!;
        youtube.Items = ["C", "A", "B"];
        switch (change)
        {
            case "deletion": youtube.Items[1] = "D"; break;
            case "missing rematch":
                scenario.AliasTrack("A", "D");
                break;
            case "reorder": youtube.Items = ["C", "B", "A"]; break;
            case "duplicate video":
                youtube.Items.Add("A");
                break;
            case "duplicate recording":
                scenario.AliasTrack("another-video", "A");
                youtube.Items[0] = "another-video";
                break;
            case "duplicate slot": youtube.GetRemoteItemId = id => id == "C" ? "slot-A" : $"slot-{id}"; break;
            case "missing slot": youtube.GetRemoteItemId = id => id == "C" ? null : $"slot-{id}"; break;
            case "synthetic slot": youtube.GetRemoteItemId = id => id == "C" ? "!missing-playlist-item:0" : $"slot-{id}"; break;
            case "opaque slot":
                youtube.Items.Insert(2, "!unavailable:hidden");
                youtube.Unavailable.Add("!unavailable:hidden");
                break;
            case "unknown unavailable video":
                youtube.Items.Insert(2, "D");
                youtube.Unavailable.Add("D");
                break;
            case "pending addition present": youtube.Items.Add("planned"); break;
            case "missing corroboration": pending.Items.RemoveAt(2); break;
            case "changed corroboration": pending.Items[2] = pending.Items[2] with { TrackId = scenario.TrackId("D") }; break;
            case "duplicate pending receipt": pending.Items.Add(pending.Items[0]); break;
            case "modern baseline":
                var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
                baseline.Items[0] = baseline.Items[0] with { RemoteItemId = "slot-A" };
                link.BaselineJson = baseline.Serialize();
                break;
            case "modern pending write": pending = pending with { TrackWrite = new(["A", "B"], ["B", "planned", "A"], []) }; break;
            case "revisioned pending write": pending = pending with { ProviderRevision = "pending-revision" }; break;
            case "allows duplicates": scenario.Playlist.AllowDuplicateTracks = true; break;
            case "outbound only": link.SyncMode = "from_cantaro"; break;
        }
        var savedBaseline = link.BaselineJson;
        var savedPending = link.PendingWriteJson = pending.Serialize();
        var remoteIds = youtube.Items.ToArray();
        await scenario.SaveAsync();
        var local = await LocalEntriesAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(local, await LocalEntriesAsync());
        Assert.Equal(remoteIds, youtube.Items);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Equal(savedBaseline, link.BaselineJson);
        Assert.Equal(savedPending, link.PendingWriteJson);
        Assert.Equal("error", link.LastSyncStatus);
        Assert.Contains("reattach", link.LastError);

        Task<List<(Guid Id, Guid? TrackId)>> LocalEntriesAsync() => scenario.Db.PlaylistEntries.AsNoTracking()
            .OrderBy(item => item.Position).Select(item => new ValueTuple<Guid, Guid?>(item.Id, item.TrackId)).ToListAsync();
    }

    [Theory]
    [InlineData("A,B")]
    [InlineData("B,planned,A")]
    public async Task LegacyYouTubeRetry_PreservesRecoveryForAnExactBeforeOrTargetMatch(string remote)
    {
        await using var scenario = await CreateLegacyYouTubeRetryScenarioAsync();
        var youtube = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        youtube.Items = [.. remote.Split(',')];
        youtube.GetRemoteItemId = null;
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default, readOnly: true);

        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Null(link.PendingWriteJson);
        var baseline = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.Equal(youtube.Items, baseline!.Items.Select(item => item.ExternalId));
    }

    private static async Task<Scenario> CreateLegacyYouTubeRetryScenarioAsync()
    {
        var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.AddTrack("planned");
        scenario.Link("youtube", ["A", "B"]);
        var youtube = scenario.Provider("youtube");
        youtube.GetRemoteItemId = id => $"slot-{id}";
        scenario.Mapping("youtube").PendingWriteJson = new PlaylistSyncBaseline(
            [youtube.SyncItem("B"), youtube.SyncItem("planned"), youtube.SyncItem("A")]).Serialize();
        return scenario;
    }

    private static void SeedYouTubeRecoveryBaseline(Scenario scenario, bool orderConflict, Guid? protectedObservationId = null)
    {
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        link.BaselineJson = new PlaylistSyncBaseline(youtube.Items.Select(id => youtube.SyncItem(id) with
        {
            RemoteItemId = youtube.GetRemoteItemId?.Invoke(id)
        }).ToList())
        {
            YouTubeRecovery = YouTubeRecoveryMode.KeepOrder,
            OrderConflict = orderConflict,
            ProtectedYouTubeObservations = protectedObservationId is { } sourceId ? [sourceId] : null
        }.Serialize();
        link.PendingWriteJson = null;
        if (orderConflict) link.LastSyncStatus = "order_conflict";
    }

    [Fact]
    public async Task RetryAfterRecognizablePartialDeletion_ResumesWithoutLosingRetainedTracks()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "C"]);
        scenario.AddTrack("D");
        scenario.Link("youtube", ["A", "B", "D"]);
        var provider = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        writer.FailAfterRemoving = "B";
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);
        Assert.Equal(["A", "D"], provider.Items);
        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.NotNull(PlaylistSyncBaseline.Parse(scenario.Mapping("youtube").PendingWriteJson)!.TrackWrite);

        writer.FailAfterRemoving = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], provider.Items);
        Assert.Null(scenario.Mapping("youtube").PendingWriteJson);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("C,B,A")]
    public async Task RetryAfterUnverifiedWrite_DoesNotOverwriteAmbiguousDeletionOrReorder(string actual)
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("youtube", ["A", "B"]);
        var provider = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        writer.FailAfterRemoving = "B";
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        provider.Items = [.. actual.Split(',')];
        writer.FailAfterRemoving = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(actual.Split(','), provider.Items);
        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Contains("reattach", scenario.Mapping("youtube").LastError);
        Assert.NotNull(scenario.Mapping("youtube").PendingWriteJson);
    }

    [Fact]
    public async Task RetryAfterUnverifiedWrite_PreservesConflictWhenAvailabilityChanges()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("youtube", ["A", "B"]);
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        var link = scenario.Mapping("youtube");
        writer.OnReconcile = () => throw new PlatformApiException("provider_unavailable", "The response was lost.", 503);
        await scenario.SaveAsync();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        var pending = link.PendingWriteJson;
        Assert.False(PlaylistSyncBaseline.Parse(pending)!.TrackWrite!.Completed);

        writer.OnReconcile = null;
        youtube.Unavailable.Add("B");
        youtube.UnavailableIdentities["B"] = (scenario.TrackId("C"), null);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "B"], youtube.Items);
        Assert.Equal(pending, link.PendingWriteJson);
        Assert.Contains("reattach", link.LastError);
        Assert.Equal(1, writer.ReconcileCount);
    }

    [Theory]
    [InlineData("A,C")]
    [InlineData("C,B,A")]
    public async Task RetryAfterVerifiedWrite_ImportsDeletionOrReorderWhenRenameFailed(string actual)
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("youtube", ["A", "B"]);
        var provider = scenario.Provider("youtube");
        var link = scenario.Mapping("youtube");
        link.DesiredName = "Approved name";
        provider.RenameFailure = new PlatformApiException("provider_unavailable", "Rename unavailable.", 503);
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.True(PlaylistSyncBaseline.Parse(link.PendingWriteJson)!.TrackWrite!.Completed);
        provider.Items = [.. actual.Split(',')];
        provider.RenameFailure = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(actual.Split(','), await scenario.CanonicalIdsAsync());
        Assert.Equal(actual.Split(','), provider.Items);
        Assert.Equal(1, scenario.Writer("youtube").ReconcileCount);
        Assert.Null(link.PendingWriteJson);
    }

    [Fact]
    public async Task FailedTrackVerification_DoesNotTreatMissingTrackAsAnExternalDeletion()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("youtube", ["A", "B"]);
        var provider = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        var link = scenario.Mapping("youtube");
        provider.AfterRead = count => { if (count == 3) provider.Items = ["A", "C"]; };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.False(PlaylistSyncBaseline.Parse(link.PendingWriteJson)!.TrackWrite!.Completed);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], provider.Items);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Contains("reattach", link.LastError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpotifyRetry_ResumesTheMissingSuffixAndKeepsEvidenceAcrossAnotherFailureAndPreflightRejection(
        bool stalePrefixProof)
    {
        var target = SpotifyBatchTarget();
        if (stalePrefixProof)
            (target[0], target[^1]) = (target[^1], target[0]);
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var link = scenario.Mapping("spotify");
        var provider = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");

        writer.FailSpotifyBatchAtOffset = 100;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(target.Take(100), provider.Items);
        var previousBaseline = link.BaselineJson;
        await AssertDurableOffsetAsync(100);

        var lookups = new List<Guid>();
        if (stalePrefixProof)
        {
            var first = await scenario.Db.PlaylistEntries.Include(entry => entry.Track).SingleAsync(entry => entry.Position == 0);
            first.Track!.Isrc = "USAAA2600001";
            Assert.False(PlaylistMatchingProgress.CanReuse(
                PlaylistMatchingProgress.Read(link.MatchingProgressJson)[first.Id], first, link));
            provider.ReadBindingDb = scenario.Db;
            provider.OnResolve = (entry, _) =>
            {
                lookups.Add(entry.Id);
                return Task.FromResult<string?>(null);
            };
            await scenario.SaveAsync();
        }

        writer.FailSpotifyBatchAtOffset = 200;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(target.Take(200), provider.Items);
        await AssertDurableOffsetAsync(200);

        writer.FailSpotifyBatchAtOffset = null;
        writer.OnReconcile = () => throw PlaylistWritePreflight.RemoteChanged();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        await AssertDurableOffsetAsync(200);

        writer.OnReconcile = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(target, provider.Items);
        Assert.Equal(target, await scenario.CanonicalIdsAsync());
        Assert.Equal([0, 100, 200], writer.SpotifyAppliedOffsets);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Empty(lookups);

        async Task AssertDurableOffsetAsync(int offset)
        {
            var storedLink = await scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            var write = PlaylistSyncBaseline.Parse(storedLink.PendingWriteJson)!.TrackWrite!;
            var checkpoint = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
            Assert.Equal(offset, checkpoint.Offset);
            Assert.Equal(provider.Revision, checkpoint.Revision);
            Assert.Equal(previousBaseline, storedLink.BaselineJson);
            Assert.Equal(target, await scenario.CanonicalIdsAsync());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpotifyRetry_AppendsEditedSuffixAfterLocalOrYouTubeRemoval(bool youtubeRemoval)
    {
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        if (youtubeRemoval)
        {
            scenario.Link("youtube", ["A"]);
            await scenario.SaveAsync();
        }
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = 100;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(target.Take(100), spotify.Items);

        if (youtubeRemoval)
            scenario.Provider("youtube").Items.Clear();
        else
        {
            var removed = await scenario.Db.PlaylistEntries.SingleAsync(entry => entry.Position == 249);
            scenario.Db.PlaylistEntries.Remove(removed);
            scenario.Playlist.SyncRevision++;
        }
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = 42, Id = Guid.NewGuid(),
            PlaylistId = scenario.Playlist.Id, TrackId = scenario.AddTrack("D"), Position = 250 });
        scenario.Playlist.SyncRevision++;
        await scenario.SaveAsync();
        spotify.OnResolve = (entry, _) => entry.TrackId == scenario.TrackId("D")
            ? throw new PlatformApiException("no_match", "No destination match.", 404)
            : Task.FromResult<string?>(null);

        writer.FailSpotifyBatchAtOffset = null;
        Assert.NotNull(scenario.Mapping("spotify").NextAttemptAt);
        scenario.Mapping("spotify").NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await scenario.SaveAsync();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, youtubeRemoval ? null : "spotify", default);

        Assert.Equal(target[..^1], spotify.Items);
        var canonical = await scenario.CanonicalIdsAsync();
        Assert.Equal(target[..^1].Append("D"), canonical);
        Assert.Equal([0, 100, 200], writer.SpotifyAppliedOffsets);
        Assert.Null(scenario.Mapping("spotify").PendingWriteJson);
        Assert.Equal("partial", scenario.Mapping("spotify").LastSyncStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpotifyRetry_ReplacesEditedPrefixAndPreservesPreviousProofUntilReplacementIsAcknowledged(
        bool loseResponse)
    {
        var target = SpotifyBatchTarget();
        (target[0], target[^1]) = (target[^1], target[0]);
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var link = scenario.Mapping("spotify");
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = 100;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        var previousPrefix = spotify.Items.ToArray();
        var previousRevision = spotify.Revision;
        var removed = await scenario.Db.PlaylistEntries.SingleAsync(entry => entry.Position == 0);
        scenario.Db.PlaylistEntries.Remove(removed);
        scenario.Playlist.SyncRevision++;
        await scenario.SaveAsync();
        var editedTarget = target[1..];

        writer.FailSpotifyBatchAtOffset = null;
        writer.OnReconcile = () => throw PlaylistWritePreflight.RemoteChanged();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        var storedLink = await scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var storedWrite = PlaylistSyncBaseline.Parse(storedLink.PendingWriteJson)!.TrackWrite!;
        Assert.Equal(editedTarget, storedWrite.Target);
        Assert.Equal(previousPrefix, storedWrite.SpotifyCheckpoint!.PreviousPrefix);
        Assert.Equal(previousRevision, storedWrite.SpotifyCheckpoint.Revision);
        Assert.Equal(previousPrefix, spotify.Items);
        var account = new PlatformAccountContext(42, 8, "spotify-owner");
        var bound = await PlaylistDestinationReadBindings.BindReadAsync(scenario.Db, account, "spotify", "spotify-playlist",
            previousPrefix.Select((id, index) => new PlaylistRemoteTrack(id, null, null, id, index)).ToArray(), default);
        Assert.NotNull(bound[0].ReadScope);
        await PlaylistExportAttemptStore.GuardReadAsync(scenario.Db, new(account, "spotify", "spotify-owner", 0),
            "spotify-playlist", bound, default);
        // Reload the durable replacement intent as a subsequent process would.
        scenario.Db.ChangeTracker.Clear();

        writer.OnReconcile = null;
        writer.FailSpotifyBatchAtOffset = loseResponse ? 0 : 100;
        writer.ApplyFailedSpotifyBatch = loseResponse;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        var write = PlaylistSyncBaseline.Parse(scenario.Mapping("spotify").PendingWriteJson)!.TrackWrite!;
        Assert.Equal(editedTarget.Take(100), spotify.Items);
        Assert.Equal(loseResponse ? previousRevision : spotify.Revision, write.SpotifyCheckpoint!.Revision);
        Assert.Equal(loseResponse ? previousPrefix : null, write.SpotifyCheckpoint.PreviousPrefix);
        if (!loseResponse)
            Assert.DoesNotContain(PlaylistSyncBaseline.Parse(scenario.Mapping("spotify").PendingWriteJson)!.Items,
                item => item.ExternalId == "A");
        writer.FailSpotifyBatchAtOffset = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(editedTarget, await scenario.CanonicalIdsAsync());
        Assert.Equal(loseResponse ? editedTarget.Take(100) : editedTarget, spotify.Items);
        Assert.Equal(loseResponse ? new[] { 0, 0 } : [0, 0, 100, 200], writer.SpotifyAppliedOffsets);
        if (loseResponse) Assert.Contains("reattach", scenario.Mapping("spotify").LastError);
        else Assert.Null(scenario.Mapping("spotify").PendingWriteJson);
    }

    [Theory]
    [InlineData("failed lookup")]
    [InlineData("stale proof")]
    [InlineData("revision drift")]
    public async Task SpotifyRetry_DoesNotWriteAnEditedTargetWithoutCurrentEvidence(string failure)
    {
        var target = SpotifyBatchTarget();
        if (failure == "stale proof")
            (target[0], target[^1]) = (target[^1], target[0]);
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var link = scenario.Mapping("spotify");
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = 100;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        var previousPrefix = spotify.Items.ToArray();
        var previousRevision = spotify.Revision;
        var previousIntent = link.PendingWriteJson;
        var entries = await scenario.Db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        (entries[0].Position, entries[1].Position) = (entries[1].Position, entries[0].Position);
        scenario.Playlist.SyncRevision++;
        var editedTarget = target.ToArray();
        (editedTarget[0], editedTarget[1]) = (editedTarget[1], editedTarget[0]);
        var lookups = new List<Guid>();
        var resolverAvailable = false;

        if (failure == "revision drift")
        {
            var finalRead = spotify.ReadCount + 2;
            spotify.AfterRead = count => { if (count == finalRead) spotify.Revision = "changed"; };
        }
        else
        {
            var unverifiedEntry = failure == "failed lookup" ? entries[^1] : entries[0];
            var matching = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
            if (failure == "stale proof")
            {
                Assert.True(PlaylistMatchingProgress.CanReuse(matching[unverifiedEntry.Id], unverifiedEntry, link));
                unverifiedEntry.Track!.Isrc = "USAAA2600001";
                Assert.False(PlaylistMatchingProgress.CanReuse(matching[unverifiedEntry.Id], unverifiedEntry, link));
                spotify.ReadBindingDb = scenario.Db;
            }
            else
            {
                matching.Remove(unverifiedEntry.Id);
                link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(matching);
            }
            spotify.OnResolve = (entry, _) =>
            {
                lookups.Add(entry.Id);
                if (entry.Id != unverifiedEntry.Id) return Task.FromResult<string?>(null);
                if (!resolverAvailable) throw new PlatformApiException("no_match", "No destination match.", 404);
                return Task.FromResult<string?>(target[0]);
            };
        }
        await scenario.SaveAsync();
        if (failure == "stale proof")
        {
            var account = new PlatformAccountContext(42, 8, "spotify-owner");
            var bound = await spotify.ReadAsync(account, link.ServicePlaylistId, default);
            Assert.Equal(100, bound.Tracks.Count);
            Assert.Equal(entries[0].TrackId, bound.Tracks[0].TrackId);
            Assert.NotNull(bound.Tracks[0].ReadScope);
        }
        writer.FailSpotifyBatchAtOffset = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(previousPrefix, spotify.Items);
        Assert.Equal(editedTarget, await scenario.CanonicalIdsAsync());
        Assert.Equal(previousIntent, link.PendingWriteJson);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal("error", link.LastSyncStatus);

        if (failure != "stale proof") return;

        Assert.Equal(previousRevision, spotify.Revision);
        Assert.Equal([entries[0].Id], lookups);
        lookups.Clear();
        resolverAvailable = true;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.True(link.LastSyncStatus == "success",
            $"Expected Spotify recovery after the resolver became available. Status: {link.LastSyncStatus}. "
            + $"Error: {link.LastError} Resolver calls on recovery: {lookups.Count}.");
        Assert.Equal([entries[0].Id], lookups);
        Assert.Equal(editedTarget, spotify.Items);
        Assert.Equal(editedTarget, await scenario.CanonicalIdsAsync());
        Assert.Equal([0, 0, 100, 200], writer.SpotifyAppliedOffsets);
        Assert.Null(link.PendingWriteJson);
    }

    [Theory]
    [InlineData("revision drift")]
    [InlineData("conflicting prefix")]
    [InlineData("unknown response")]
    [InlineData("lost final response")]
    [InlineData("missing revision")]
    [InlineData("mismatched scope")]
    public async Task SpotifyRetry_RequiresTheExactScopedCheckpoint(string mismatch)
    {
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var link = scenario.Mapping("spotify");
        var provider = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = mismatch switch
        {
            "unknown response" => 0,
            "lost final response" => 200,
            _ => 100
        };
        writer.ApplyFailedSpotifyBatch = mismatch is "unknown response" or "lost final response";
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Equal(target.Take(mismatch == "lost final response" ? 250 : 100), provider.Items);

        switch (mismatch)
        {
            case "revision drift":
                provider.Revision = "changed";
                break;
            case "conflicting prefix":
                provider.Items[0] = provider.Items[1];
                break;
            case "missing revision":
                provider.Revision = "";
                break;
            case "mismatched scope":
                var pending = PlaylistSyncBaseline.Parse(link.PendingWriteJson)!;
                var write = pending.TrackWrite!;
                link.PendingWriteJson = (pending with
                {
                    TrackWrite = write with { SpotifyCheckpoint = write.SpotifyCheckpoint! with { MappingId = Guid.NewGuid() } }
                }).Serialize();
                await scenario.SaveAsync();
                break;
        }

        var evidence = link.PendingWriteJson;
        var prefix = provider.Items.ToArray();
        writer.FailSpotifyBatchAtOffset = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(prefix, provider.Items);
        Assert.Equal(target, await scenario.CanonicalIdsAsync());
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(evidence, link.PendingWriteJson);
        Assert.Contains("reattach", link.LastError);
    }

    private static string[] SpotifyBatchTarget() =>
        [.. Enumerable.Range(0, 249).Select(index => index % 2 == 0 ? "B" : "C"), "A"];

    private static async Task<Scenario> CreateSpotifyBatchScenarioAsync(string[] target)
    {
        var scenario = await Scenario.CreateAsync(target);
        scenario.Playlist.AllowDuplicateTracks = true;
        scenario.Link("spotify", ["B", "A"]);
        scenario.Provider("spotify").Revision = "before";
        var link = scenario.Mapping("spotify");
        var entries = await scenario.Db.PlaylistEntries.Include(entry => entry.Track).ToListAsync();
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(entries.ToDictionary(entry => entry.Id,
            entry => PlaylistMatchingProgress.Create(link, entry, target[entry.Position])));
        await scenario.SaveAsync();
        return scenario;
    }

    [Fact]
    public async Task WriterSnapshotRejection_ClearsIntentAndAcknowledgesNextReadNormally()
    {
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        scenario.Link("spotify", ["A", "B"]);
        var provider = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.OnReconcile = () =>
        {
            provider.Items = ["A"];
            throw new PlatformApiException("remote_changed", "Expected snapshot changed.", 409);
        };
        await scenario.SaveAsync();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);
        Assert.Null(scenario.Mapping("spotify").PendingWriteJson);
        Assert.Equal(["A", "B"], writer.Expected!.Tracks.Select(track => track.ExternalId));

        writer.OnReconcile = null;
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", default);

        Assert.Equal(["A", "C"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A", "C"], provider.Items);
    }

    [Fact]
    public async Task InitializeLinkValidatesTheSameReadInsideLeaseBeforeReplacingCantaroTracks()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("spotify", ["B"]);
        var link = scenario.Mapping("spotify");
        link.State = "paused";
        link.InitialMode = "platform";
        await scenario.SaveAsync();
        var validated = false;

        await Assert.ThrowsAsync<PlatformApiException>(() => scenario.Coordinator.InitializeLinkAsync(
            42, scenario.Playlist.Id, link.Id, "platform", default, (playlist, snapshot, _) =>
            {
                Assert.NotNull(playlist.SyncLeaseId);
                Assert.Equal(["B"], snapshot.Tracks.Select(item => item.ExternalId));
                validated = true;
                throw new PlatformApiException("stale_preview", "Review the updated playlist.", 409);
            }));

        Assert.True(validated);
        Assert.Equal(1, scenario.Provider("spotify").ReadCount);
        Assert.Equal(["A"], await scenario.CanonicalIdsAsync());
        Assert.Equal("paused", link.State);
    }

    [Fact]
    public async Task ResolutionThatDeduplicatesCanonicalEntries_DoesNotExportStaleDuplicate()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        var observation = new TrackObservation { OwnerUserId = scenario.Playlist.UserId, InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "Y",
            Title = "Same recording", MatchStatus = TrackMatchingStatuses.Pending
         };
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scenario.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scenario.Playlist.Id, Position = 1,
            TrackObservationId = observation.Id, TrackObservation = observation
        });
        scenario.Link("spotify", ["A"]);
        await scenario.SaveAsync();
        scenario.Provider("spotify").OnResolve = async (entry, ct) =>
        {
            if (entry.TrackObservation?.ExternalId != "Y") return null;
            // Resolve by entry ID like the provider. The input is a read-only
            // projection and the matching worker can coalesce its persisted row.
            scenario.Db.PlaylistEntries.Remove(await scenario.Db.PlaylistEntries.SingleAsync(row => row.Id == entry.Id, ct));
            await scenario.Db.SaveChangesAsync(ct);
            return "A";
        };

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "spotify", CancellationToken.None);

        Assert.Equal(["A"], await scenario.CanonicalIdsAsync());
        Assert.Equal(["A"], scenario.Provider("spotify").Items);
    }

    [Fact]
    public async Task DuplicateMode_PreservesTheSurvivingProviderOccurrence()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Playlist.AllowDuplicateTracks = true;
        scenario.AliasTrack("video-first", "A");
        scenario.AliasTrack("video-second", "A");
        var first = new TrackObservation { OwnerUserId = scenario.Playlist.UserId, InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video-first",
            Title = "Song", MatchStatus = TrackMatchingStatuses.Matched,
            TrackId = scenario.TrackId("A")
         };
        var second = new TrackObservation { OwnerUserId = scenario.Playlist.UserId, InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "video-second",
            Title = "Song", MatchStatus = TrackMatchingStatuses.Matched,
            TrackId = scenario.TrackId("A")
         };
        scenario.Db.TrackObservations.AddRange(first, second);
        var firstEntry = await scenario.Db.PlaylistEntries.SingleAsync();
        var originalAddedAt = DateTimeOffset.UtcNow.AddDays(-3);
        firstEntry.TrackObservation = first;
        firstEntry.TrackObservationId = first.Id;
        firstEntry.AddedAt = originalAddedAt;
        var secondEntryId = Guid.NewGuid();
        scenario.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scenario.Playlist.UserId,
            Id = secondEntryId, PlaylistId = scenario.Playlist.Id, Position = 1,
            TrackId = scenario.TrackId("A"), TrackObservation = second,
            TrackObservationId = second.Id, AddedAt = originalAddedAt.AddHours(1)
        });
        scenario.Provider("youtube").Observations["video-first"] = first.Id;
        scenario.Provider("youtube").Observations["video-second"] = second.Id;
        scenario.Link("youtube", ["video-first", "video-second"]);
        var link = scenario.Mapping("youtube");
        link.State = "paused";
        scenario.Provider("youtube").Items = ["video-second", "video-first"];
        await scenario.SaveAsync();

        await scenario.Coordinator.InitializeLinkAsync(42, scenario.Playlist.Id, link.Id, "platform", CancellationToken.None);

        var reordered = await scenario.Db.PlaylistEntries.AsNoTracking()
            .Where(entry => entry.PlaylistId == scenario.Playlist.Id)
            .OrderBy(entry => entry.Position).ToListAsync();
        Assert.Equal([secondEntryId, firstEntry.Id], reordered.Select(entry => entry.Id));
        Assert.Equal([originalAddedAt.AddHours(1), originalAddedAt], reordered.Select(entry => entry.AddedAt));

        scenario.Provider("youtube").Items = ["video-second"];

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", CancellationToken.None);

        var survivor = Assert.Single(await scenario.Db.PlaylistEntries.AsNoTracking()
            .Include(entry => entry.TrackObservation).ToListAsync());
        Assert.Equal(secondEntryId, survivor.Id);
        Assert.Equal(originalAddedAt.AddHours(1), survivor.AddedAt);
        Assert.Equal(0, survivor.Position);
        Assert.Equal("video-second", survivor.TrackObservation?.ExternalId);
        Assert.Equal(["video-second"], scenario.Provider("youtube").Items);
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Dictionary<string, Guid> _trackIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, FakeProvider> _providers = [];
        private readonly Dictionary<string, FakeWriter> _writers = [];

        private Scenario(ApplicationDbContext db, Playlist playlist, TimeProvider clock)
        {
            Db = db;
            Playlist = playlist;
            foreach (var service in new[] { "youtube", "spotify" })
            {
                var provider = new FakeProvider(service, _trackIds);
                _providers[service] = provider;
                _writers[service] = new FakeWriter(provider);
            }
            Coordinator = new PlaylistSyncCoordinator(db, _providers.Values, _writers.Values,
                clock, NullLogger<PlaylistSyncCoordinator>.Instance);
        }

        public ApplicationDbContext Db { get; }
        public Playlist Playlist { get; }
        public PlaylistSyncCoordinator Coordinator { get; }
        public FakeProvider Provider(string service) => _providers[service];
        public FakeWriter Writer(string service) => _writers[service];
        public Guid TrackId(string id) => _trackIds[id];
        public string TrackName(Guid id) => _trackIds.Single(pair => pair.Value == id).Key;
        public void AliasTrack(string alias, string existing) => _trackIds[alias] = _trackIds[existing];
        public Guid AddTrack(string id)
        {
            var trackId = Guid.NewGuid();
            _trackIds[id] = trackId;
            Db.Tracks.Add(new Track {  Id = trackId });
            return trackId;
        }
        public ServicePlaylistMapping Mapping(string service) => Db.ServicePlaylistMappings.Local.Single(item => item.Service == service);

        public static async Task<Scenario> CreateAsync(string[] initial, TimeProvider? clock = null)
        {
            clock ??= TimeProvider.System;
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 42, Name = "Road songs",
                SyncEnabled = true, NextSyncAt = clock.GetUtcNow() };
            db.Playlists.Add(playlist);
            var scenario = new Scenario(db, playlist, clock);
            foreach (var id in new[] { "A", "B", "C" })
            {
                var trackId = Guid.NewGuid();
                scenario._trackIds[id] = trackId;
                db.Tracks.Add(new Track {  Id = trackId });
            }
            for (var position = 0; position < initial.Length; position++)
                db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = playlist.UserId,
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id,
                    TrackId = scenario._trackIds[initial[position]], Position = position
                });
            foreach (var (service, accountId) in new[] { ("youtube", 7), ("spotify", 8) })
                db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
                {
                    Id = accountId, UserId = 42, Service = service,
                    ExternalAccountId = $"{service}-owner", ConnectionState = "connected"
                });
            await db.SaveChangesAsync();
            return scenario;
        }

        public void Link(string service, string[] baseline)
        {
            var provider = Provider(service);
            provider.Items = [.. baseline];
            var accountId = service == "youtube" ? 7 : 8;
            Db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = Playlist.Id, UserId = 42,
                ConnectedServiceAccountId = accountId, ExternalAccountId = $"{service}-owner",
                Service = service, ServicePlaylistId = $"{service}-playlist",
                SyncMode = "bidirectional", State = "active", BaselineName = Playlist.Name,
                BaselineJson = new PlaylistSyncBaseline(baseline.Select(provider.SyncItem).ToList()).Serialize()
            });
        }

        public Task SaveAsync() => Db.SaveChangesAsync();

        public async Task CheckpointMatchAsync(string service, string externalId)
        {
            var link = Mapping(service);
            var entry = await Db.PlaylistEntries.Include(item => item.Track).ThenInclude(track => track!.ProviderItems)
                .Include(item => item.TrackObservation).SingleAsync();
            link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
            {
                [entry.Id] = PlaylistMatchingProgress.Create(link, entry, externalId)
            });
            await SaveAsync();
        }

        public async Task<string[]> CanonicalIdsAsync()
        {
            var entries = await Db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
                .Where(item => item.PlaylistId == Playlist.Id).OrderBy(item => item.Position).ToListAsync();
            return entries.Select(entry => entry.TrackId is { } trackId
                ? _trackIds.Single(pair => pair.Value == trackId).Key
                : entry.TrackObservation?.ExternalId ?? "?").ToArray();
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FakeProvider(string service, Dictionary<string, Guid> trackIds) : IPlaylistSyncProvider
    {
        public string? ArtworkUrl { get; set; }
        public string PlatformId => service;
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext account, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PlaylistRemoteCatalogItem>>([]);
        public List<string> Items { get; set; } = [];
        public string Name { get; set; } = "Road songs";
        public string? ExpectedName { get; private set; }
        public int RenameCount { get; private set; }
        public Exception? RenameFailure { get; set; }
        public Dictionary<string, Guid> Observations { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unavailable { get; } = [];
        public Dictionary<string, (Guid? TrackId, Guid? ObservationId)> UnavailableIdentities { get; } = new(StringComparer.Ordinal);
        public bool IsComplete { get; set; } = true;
        public string? Revision { get; set; }
        public int ReadCount { get; private set; }
        public Func<PlatformAccountContext, string, Task>? BeforeRead { get; set; }
        public Action<int>? AfterRead { get; set; }
        public Func<string, string?>? GetRemoteItemId { get; set; }
        public ApplicationDbContext? ReadBindingDb { get; set; }
        public Func<PlaylistEntry, CancellationToken, Task<string?>>? OnResolve { get; set; }
        public PlaylistSyncItem SyncItem(string id) => new(
            trackIds.TryGetValue(id, out var trackId) ? trackId : null,
            Observations.TryGetValue(id, out var observationId) ? observationId : null,
            id, PlatformId);

        public async Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account,
            string playlistId, CancellationToken cancellationToken)
        {
            ReadCount++;
            if (BeforeRead is { } beforeRead) await beforeRead(account, playlistId);
            AfterRead?.Invoke(ReadCount);
            var items = Items.Select((id, index) =>
            {
                var available = !Unavailable.Contains(id);
                var item = SyncItem(id);
                var remoteItemId = GetRemoteItemId?.Invoke(id);
                return !available && UnavailableIdentities.TryGetValue(id, out var identity)
                    ? new PlaylistRemoteTrack(id, identity.TrackId, identity.ObservationId, id, index, IsAvailable: false, RemoteItemId: remoteItemId)
                    : new PlaylistRemoteTrack(id, item.TrackId, item.ObservationId, id, index, available, RemoteItemId: remoteItemId);
            }).ToArray();
            IReadOnlyList<PlaylistRemoteTrack> tracks = items;
            if (ReadBindingDb is { } db)
            {
                var raw = items.Select(item => item with { TrackId = null, ObservationId = null }).ToArray();
                tracks = await PlaylistDestinationReadBindings.BindReadAsync(db, account, PlatformId, playlistId, raw, cancellationToken);
                await PlaylistExportAttemptStore.GuardReadAsync(db,
                    new(account, PlatformId, account.ExpectedExternalAccountId!, 0), playlistId, tracks, cancellationToken);
            }
            return new PlaylistRemoteSnapshot(playlistId, Name, tracks, Revision ?? $"revision-{ReadCount}", IsComplete)
                { ArtworkUrl = ArtworkUrl };
        }

        public async Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry,
            CancellationToken cancellationToken)
        {
            if (OnResolve is not null && await OnResolve(entry, cancellationToken) is { } resolved)
                return resolved;
            if (entry.TrackObservation?.SourceType == PlatformId)
                return entry.TrackObservation.ExternalId;
            var id = entry.TrackId is { } trackId
                ? trackIds.FirstOrDefault(pair => pair.Value == trackId).Key : null;
            return id;
        }

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name,
            string expectedName, CancellationToken cancellationToken)
        {
            ExpectedName = expectedName;
            return RenameAsync(account, playlistId, name, cancellationToken);
        }

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name,
            CancellationToken cancellationToken)
        {
            RenameCount++;
            if (RenameFailure is { } failure) throw failure;
            Name = name;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(PlatformAccountContext account, string playlistId,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeWriter(FakeProvider provider) : ISpotifyPlaylistBatchWriter
    {
        public string PlatformId => provider.PlatformId;
        public int ReconcileCount { get; private set; }
        public int CreateCount { get; private set; }
        public string? FailAfterRemoving { get; set; }
        public Exception? CreationFailure { get; set; }
        public Action? OnReconcile { get; set; }
        public int? FailSpotifyBatchAtOffset { get; set; }
        public bool ApplyFailedSpotifyBatch { get; set; }
        private int _spotifyWriteCount;
        public List<int> SpotifyAppliedOffsets { get; } = [];
        public IReadOnlyList<string>? Requested { get; private set; }
        public (PlatformAccountContext Account, string PlaylistId)? ReconcileDestination { get; private set; }
        public PlaylistRemoteSnapshot? Expected { get; private set; }
        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name,
            CancellationToken cancellationToken)
        {
            CreateCount++;
            provider.Items = [];
            if (CreationFailure is { } failure) throw failure;
            return Task.FromResult($"{PlatformId}-created");
        }
        public Task ValidateDestinationAsync(PlatformAccountContext account, string playlistId,
            CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ReconcileAsync(PlatformAccountContext account, string playlistId,
            IReadOnlyList<string> trackIds, PlaylistRemoteSnapshot expected, CancellationToken cancellationToken)
        {
            Expected = expected;
            ReconcileCount++;
            ReconcileDestination = (account, playlistId);
            Requested = trackIds.ToArray();
            OnReconcile?.Invoke();
            if (FailAfterRemoving is { } removed)
            {
                provider.Items.Remove(removed);
                throw new PlatformApiException("provider_unavailable", "The response was lost after partial mutation.", 503);
            }
            provider.Items = [.. trackIds.Where(id => !provider.Unavailable.Contains(id)), .. provider.Items.Where(provider.Unavailable.Contains)];
            return Task.CompletedTask;
        }

        public async Task ReconcileBatchesAsync(PlatformAccountContext account, string playlistId,
            IReadOnlyList<string> trackIds, PlaylistRemoteSnapshot expected, int? resumeOffset,
            Func<int, string, Task> checkpoint, CancellationToken cancellationToken,
            Func<int?, Task>? beforeSend = null, Func<Task>? onRejected = null)
        {
            if (PlatformId != "spotify" || provider.Revision is null)
            {
                await ReconcileAsync(account, playlistId, trackIds, expected, cancellationToken);
                return;
            }

            Expected = expected;
            Requested = trackIds.ToArray();
            ReconcileCount++;
            OnReconcile?.Invoke();
            var offset = resumeOffset ?? 0;
            foreach (var batch in trackIds.Skip(offset).Chunk(100))
            {
                var fail = offset == FailSpotifyBatchAtOffset;
                if (fail && !ApplyFailedSpotifyBatch)
                    throw new HttpRequestException("Batch failed before it was applied.");
                if (beforeSend is not null) await beforeSend(offset == 0 ? null : offset + batch.Length);
                if (offset == 0) provider.Items.Clear();
                provider.Items.AddRange(batch);
                SpotifyAppliedOffsets.Add(offset);
                offset += batch.Length;
                provider.Revision = $"write-{++_spotifyWriteCount}";
                if (fail) throw new HttpRequestException("Response was lost.");
                await checkpoint(offset, provider.Revision);
            }
        }
    }

    private static ServiceProvider SchedulerServices(Scenario scenario)
    {
        var services = new ServiceCollection();
        services.AddSingleton(scenario.Db);
        services.AddSingleton(scenario.Coordinator);
        return services.BuildServiceProvider();
    }

    private static PlaylistSyncScheduler Scheduler(ServiceProvider services, bool enabled, bool automaticEnabled,
        TimeProvider? clock = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["MusicPlaylistSync:Enabled"] = enabled.ToString(),
            ["MusicPlaylistSync:AutomaticEnabled"] = automaticEnabled.ToString()
        }).Build();
        return new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(), configuration,
            clock ?? TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);
    }
}
