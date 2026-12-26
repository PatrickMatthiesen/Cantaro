using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("spotify")]
    [InlineData("order")]
    public async Task LegacyYouTubeRetry_KeepsMissingSourceWhenSpotifySuppliesItsRecording(string? mode)
    {
        await using var scenario = await CreateMissingYouTubeReferenceScenarioAsync();
        var link = scenario.Mapping("youtube");
        var writer = scenario.Writer("youtube");
        writer.OnReconcile = () => throw PlaylistWritePreflight.RemoteChanged();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal(YouTubeRecoveryMode.KeepOrder, PlaylistSyncBaseline.Parse(link.BaselineJson)!.YouTubeRecovery);

        var entry = await scenario.Db.PlaylistEntries.Include(row => row.TrackObservation)
            .SingleAsync(row => row.TrackObservationId != null);
        var sourceId = entry.TrackObservationId;
        entry.TrackId = entry.TrackObservation!.TrackId = scenario.AddTrack("spotify-match");
        entry.TrackObservation.MatchStatus = TrackMatchingStatuses.Matched;
        scenario.Link("spotify", []);
        scenario.Provider("spotify").Items.Add("spotify-match");
        writer.OnReconcile = null;
        link.NextAttemptAt = null;
        await scenario.SaveAsync();

        if (mode == "order")
        {
            var spotify = scenario.Mapping("spotify");
            spotify.LastSyncStatus = "order_conflict";
            await scenario.SaveAsync();
            await scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, spotify.Id, "platform", default);
        }
        else
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, mode, default);
        if (mode is not null)
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        var saved = await scenario.Db.PlaylistEntries.AsNoTracking().SingleAsync(row => row.Id == entry.Id);
        Assert.Equal(sourceId, saved.TrackObservationId);
        Assert.Equal("youtube", saved.SourceService);
        Assert.Equal(2, writer.ReconcileCount);
        Assert.NotNull(writer.Requested);
        Assert.DoesNotContain("spotify-match", writer.Requested);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyYouTubeRetry_ProtectsMissingSourceWhenAnotherVideoMatchesItsRecording(bool resolveOrder)
    {
        await using var scenario = await CreateMissingYouTubeReferenceScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var retainedId = scenario.TrackId("retained");
        (await scenario.Db.PlaylistEntries.SingleAsync(row => row.TrackId == retainedId)).Position = -1;
        await scenario.SaveAsync();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
        Assert.Equal("order_conflict", link.LastSyncStatus);

        var entry = await scenario.Db.PlaylistEntries.Include(row => row.TrackObservation)
            .SingleAsync(row => row.TrackObservationId != null);
        entry.TrackId = entry.TrackObservation!.TrackId = scenario.AddTrack("another-video");
        entry.TrackObservation.MatchStatus = TrackMatchingStatuses.Matched;
        youtube.Items.Add("another-video");
        link.NextAttemptAt = null;
        await scenario.SaveAsync();
        var before = await ReadRecoveryEntriesAsync(scenario);
        var baseline = link.BaselineJson;

        if (resolveOrder)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, link.Id, "platform", default));
            Assert.Equal("interrupted_playlist_write", error.Code);
        }
        else
        {
            await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);
            Assert.Equal("error", link.LastSyncStatus);
        }
        Assert.Equal(before, await ReadRecoveryEntriesAsync(scenario));
        Assert.Equal(baseline, link.BaselineJson);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    [Fact]
    public async Task LegacyYouTubeRetry_ImportsIndependentAdditionsAndKeepsMissingReferenceAcrossRetry()
    {
        await using var scenario = await CreateMissingYouTubeReferenceScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        var originals = await ReadRecoveryEntriesAsync(scenario);
        writer.OnReconcile = () => throw PlaylistWritePreflight.RemoteChanged();

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(["D", "E", "A", "retained", "local-only"], writer.Requested);
        Assert.Equal(["D", "E", "A", "B", "C", "retained"], youtube.Items);
        Assert.Equal(["D", "E", "A", "missing", "B", "C", "retained", "local-only"],
            await scenario.CanonicalIdsAsync());
        Assert.Equal(YouTubeRecoveryMode.KeepOrder, PlaylistSyncBaseline.Parse(link.BaselineJson)!.YouTubeRecovery);

        writer.OnReconcile = null;
        link.NextAttemptAt = null;
        await scenario.SaveAsync();
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(2, writer.ReconcileCount);
        Assert.Equal(["D", "E", "A", "retained", "local-only"], writer.Requested);
        Assert.Equal(["D", "E", "A", "retained", "local-only", "B", "C"], youtube.Items);
        Assert.Equal(["D", "E", "A", "missing", "B", "C", "retained", "local-only"],
            await scenario.CanonicalIdsAsync());
        await AssertOriginalEntriesRetainedAsync(scenario, originals);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal("partial", link.LastSyncStatus);
        Assert.Equal(1, link.UnresolvedCount);
        Assert.Equal(youtube.Items, PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items.Select(item => item.ExternalId));
        var source = await scenario.Db.TrackObservations.AsNoTracking().SingleAsync();
        Assert.Equal(TrackMatchingStatuses.Pending, source.MatchStatus);
        Assert.Null(source.TrackId);
        var attempted = await scenario.Db.PlaylistExportAttempts.AsNoTracking().Select(item => item.ExternalTrackId).ToListAsync();
        Assert.Contains("local-only", attempted);
        Assert.DoesNotContain("missing", attempted);
    }

    [Fact]
    public async Task LegacyYouTubeRetry_KeepsMissingReferenceWhenUserResolvesOrderConflict()
    {
        await using var scenario = await CreateMissingYouTubeReferenceScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        var retainedTrackId = scenario.TrackId("retained");
        var retained = await scenario.Db.PlaylistEntries.SingleAsync(entry => entry.TrackId == retainedTrackId);
        retained.Position = -1;
        await scenario.SaveAsync();
        var originals = await ReadRecoveryEntriesAsync(scenario);

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal("order_conflict", link.LastSyncStatus);
        Assert.Equal(0, writer.ReconcileCount);
        Assert.Equal(["D", "E", "A", "B", "C", "retained"], youtube.Items);
        Assert.Equal(["D", "E", "retained", "A", "missing", "B", "C", "local-only"],
            await scenario.CanonicalIdsAsync());

        await scenario.Coordinator.ResolveOrderAsync(42, scenario.Playlist.Id, link.Id, "cantaro", default);
        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(["D", "E", "retained", "A", "local-only"], writer.Requested);
        Assert.Equal(["D", "E", "retained", "A", "local-only", "B", "C"], youtube.Items);
        Assert.Equal(["D", "E", "retained", "A", "missing", "B", "C", "local-only"],
            await scenario.CanonicalIdsAsync());
        await AssertOriginalEntriesRetainedAsync(scenario, originals);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal("partial", link.LastSyncStatus);
    }

    [Theory]
    [InlineData("resolved receipt")]
    [InlineData("resolved entry")]
    [InlineData("observation has recording")]
    [InlineData("different entry source")]
    [InlineData("different observation source")]
    [InlineData("different video")]
    [InlineData("different playlist")]
    [InlineData("private input")]
    [InlineData("catalog input")]
    [InlineData("nonpending observation")]
    [InlineData("two missing references")]
    [InlineData("no net growth")]
    [InlineData("reordered originals")]
    public async Task LegacyYouTubeRetry_RejectsMissingReferenceWithoutExactSourceProof(string change)
    {
        await using var scenario = await CreateMissingYouTubeReferenceScenarioAsync();
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var entry = await scenario.Db.PlaylistEntries.Include(item => item.TrackObservation)
            .SingleAsync(item => item.TrackObservationId != null);
        var source = entry.TrackObservation!;
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        var pending = PlaylistSyncBaseline.Parse(link.PendingWriteJson)!;
        switch (change)
        {
            case "resolved receipt":
                var recording = scenario.AddTrack("resolved");
                baseline.Items[1] = baseline.Items[1] with { TrackId = recording };
                pending.Items[1] = baseline.Items[1];
                break;
            case "resolved entry": entry.TrackId = scenario.AddTrack("resolved"); break;
            case "observation has recording": source.TrackId = scenario.AddTrack("resolved"); break;
            case "different entry source": entry.SourceService = "spotify"; break;
            case "different observation source": source.SourceType = "spotify"; break;
            case "different video": source.ExternalId = "other-video"; break;
            case "different playlist":
                var otherPlaylist = new Playlist { Id = Guid.NewGuid(), UserId = source.OwnerUserId, Name = "Other playlist" };
                scenario.Db.Playlists.Add(otherPlaylist);
                entry.PlaylistId = otherPlaylist.Id;
                foreach (var row in await scenario.Db.PlaylistEntries.Where(item => item.Position > 1).ToListAsync())
                    row.Position--;
                break;
            case "private input":
                source.InputKind = ObservationInputKind.Private;
                source.Title = "Private title";
                source.PrivateInputJson = "{}";
                break;
            case "catalog input":
                var catalogItem = new ProviderCatalogItem
                {
                    Id = Guid.NewGuid(), SourceType = "youtube", ExternalId = "missing", FactsJson = "{}"
                };
                scenario.Db.ProviderCatalogItems.Add(catalogItem);
                source.ProviderCatalogItem = catalogItem;
                break;
            case "nonpending observation": source.MatchStatus = TrackMatchingStatuses.NoMatch; break;
            case "two missing references":
                var retainedId = scenario.TrackId("retained");
                var retained = await scenario.Db.PlaylistEntries.SingleAsync(item => item.TrackId == retainedId);
                retained.TrackId = null;
                retained.SourceService = "youtube";
                var otherSource = NewYouTubeReference(scenario, "retained");
                scenario.Db.TrackObservations.Add(otherSource);
                retained.TrackObservation = otherSource;
                baseline.Items[4] = new PlaylistSyncItem(null, otherSource.Id, "retained", "youtube");
                pending.Items[4] = baseline.Items[4];
                scenario.AddTrack("F");
                youtube.Items = ["D", "E", "F", "A", "B", "C"];
                break;
            case "no net growth": youtube.Items.Remove("E"); break;
            case "reordered originals": youtube.Items = ["D", "E", "retained", "B", "C", "A"]; break;
        }

        var originalBaseline = link.BaselineJson = baseline.Serialize();
        var originalPending = link.PendingWriteJson = pending.Serialize();
        var remote = youtube.Items.ToArray();
        await scenario.SaveAsync();
        var local = await ReadRecoveryEntriesAsync(scenario);

        await scenario.Coordinator.RunAsync(42, scenario.Playlist.Id, "youtube", default);

        Assert.Equal("error", link.LastSyncStatus);
        Assert.Contains("reattach", link.LastError);
        Assert.Equal(originalBaseline, link.BaselineJson);
        Assert.Equal(originalPending, link.PendingWriteJson);
        Assert.Equal(local, await ReadRecoveryEntriesAsync(scenario));
        Assert.Equal(remote, youtube.Items);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
    }

    private static async Task<Scenario> CreateMissingYouTubeReferenceScenarioAsync()
    {
        var scenario = await Scenario.CreateAsync(["A", "B", "C"]);
        var youtube = scenario.Provider("youtube");
        var source = NewYouTubeReference(scenario, "missing");
        var entries = await scenario.Db.PlaylistEntries.Where(entry => entry.Position > 0).ToListAsync();
        foreach (var entry in entries) entry.Position++;
        scenario.Db.PlaylistEntries.AddRange(
            new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = source.OwnerUserId, PlaylistId = scenario.Playlist.Id,
                Position = 1, SourceService = "youtube", TrackObservation = source
            },
            new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = source.OwnerUserId, PlaylistId = scenario.Playlist.Id,
                Position = 4, TrackId = scenario.AddTrack("retained")
            },
            new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = source.OwnerUserId, PlaylistId = scenario.Playlist.Id,
                Position = 5, TrackId = scenario.AddTrack("local-only")
            });
        foreach (var id in new[] { "D", "E", "planned" }) scenario.AddTrack(id);
        youtube.Observations.Add("missing", source.Id);
        string[] original = ["A", "missing", "B", "C", "retained"];
        scenario.Link("youtube", original);
        scenario.Mapping("youtube").PendingWriteJson = new PlaylistSyncBaseline(
            [.. original.Select(youtube.SyncItem), youtube.SyncItem("planned")]).Serialize();
        youtube.GetRemoteItemId = id => $"slot-{id}";
        youtube.Items = ["D", "E", "A", "B", "C", "retained"];
        youtube.Unavailable.UnionWith(["B", "C"]);
        youtube.UnavailableIdentities["B"] = (null, null);
        youtube.UnavailableIdentities["C"] = (null, null);
        await scenario.SaveAsync();
        return scenario;
    }

    private static TrackObservation NewYouTubeReference(Scenario scenario, string externalId) => new()
    {
        Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, SourceType = "youtube", ExternalId = externalId,
        InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Pending
    };

    private static async Task<(Guid Id, int Position, Guid? TrackId, Guid? ObservationId)[]> ReadRecoveryEntriesAsync(Scenario scenario)
        => await scenario.Db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == scenario.Playlist.Id)
            .OrderBy(entry => entry.Position).Select(entry => new ValueTuple<Guid, int, Guid?, Guid?>(
                entry.Id, entry.Position, entry.TrackId, entry.TrackObservationId)).ToArrayAsync();

    private static async Task AssertOriginalEntriesRetainedAsync(Scenario scenario,
        (Guid Id, int Position, Guid? TrackId, Guid? ObservationId)[] originals)
    {
        var current = await ReadRecoveryEntriesAsync(scenario);
        Assert.All(originals, entry => Assert.Contains(current,
            item => item.Id == entry.Id && item.TrackId == entry.TrackId && item.ObservationId == entry.ObservationId));
    }
}
