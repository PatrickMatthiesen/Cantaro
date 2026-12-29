using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistDestinationReadBindingsTests : PlaylistUnmatchedReviewTestBase
{
    [Fact]
    public async Task SuppliedGraph_RefreshesChangedRowsOnlyAfterMaterializedBinding()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var changed = scope.Entry;
        var unchanged = scope.AddEntry("Other recording", "other-video");
        await scope.Db.SaveChangesAsync();
        List<PlaylistEntry> entries = [changed, unchanged];
        await using (var update = scope.NewContext())
            await update.TrackObservations.Where(source => source.Id == changed.TrackObservationId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(source => source.Artist, "Updated artist"));

        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var raw = new PlaylistRemoteTrack("exported-video", null, null, "Exported video", 0);
        await PlaylistDestinationReadBindings.BindReadAsync(scope.Db, account, "youtube", scope.Link.ServicePlaylistId,
            [raw], default, syncingMappingId: scope.Link.Id, localEntries: entries);
        Assert.Same(changed, entries[0]);
        Assert.NotEqual("Updated artist", changed.TrackObservation!.Artist);

        await PlaylistDestinationReadBindings.BindAsync(scope.Db, scope.Link, account, [], default, localEntries: entries);
        Assert.Equal(changed.Id, entries[0].Id);
        Assert.Equal("Updated artist", entries[0].TrackObservation!.Artist);
        Assert.Same(unchanged, entries[1]);
    }

    [Theory]
    [InlineData(true, "binding.observation_changed")]
    [InlineData(false, "binding.conflicting_assignment")]
    public async Task SuppliedGraph_RevalidatesBoundReadAfterEvidenceChanges(bool changeObservation, string reason)
    {
        const string videoId = "exported-video";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var entry = scope.Entry;
        var receipt = new PlaylistSyncItem(entry.TrackId, entry.TrackObservationId, videoId, "youtube",
            PlaylistDestinationBinding.From(scope.Link, entry)) { RemoteItemId = "item-0" };
        scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt]).Serialize();
        await scope.Db.SaveChangesAsync();

        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var raw = new PlaylistRemoteTrack(videoId, null, null, "Exported video", 0, RemoteItemId: "item-0");
        var scoped = Assert.Single(await PlaylistDestinationReadBindings.BindReadAsync(scope.Db, account, "youtube",
            scope.Link.ServicePlaylistId, [raw], default, syncingMappingId: scope.Link.Id, localEntries: [entry]));
        Assert.NotNull(scoped.ReadScope);
        Assert.Equal(entry.TrackId, scoped.TrackId);

        await using (var update = scope.NewContext())
        {
            var replacement = new Track { Id = Guid.NewGuid() };
            update.Tracks.Add(replacement);
            await update.SaveChangesAsync();
            if (changeObservation)
                await update.TrackObservations.Where(source => source.Id == entry.TrackObservationId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(source => source.TrackId, replacement.Id));
            else
            {
                var assignment = new ProviderCatalogItem { Id = Guid.NewGuid(), SourceType = "youtube",
                    ExternalId = videoId, TrackId = replacement.Id, FactsJson = "{}" };
                scope.VerifyMapping(assignment);
                update.ProviderCatalogItems.Add(assignment);
                await update.SaveChangesAsync();
            }
        }

        var materialized = PlaylistSyncItem.From(scoped, "youtube") with { RemoteItemId = scoped.RemoteItemId };
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => PlaylistDestinationReadBindings.BindAsync(
            scope.Db, scope.Link, account, [materialized], default, localEntries: [entry]));
        Assert.Equal(reason, error.DiagnosticReason);
        Assert.Equal(receipt.TrackId, entry.TrackObservation!.TrackId);
    }

    [Theory]
    [InlineData(true, true, null)]
    [InlineData(false, true, "binding.protected_export_unverified")]
    [InlineData(true, false, "binding.protected_export_unverified")]
    public async Task PinnedWrite_AllowsHoldsOnlyForTheSyncingMapping(bool pinned, bool syncingMapping, string? diagnostic)
    {
        const string videoId = "duplicate-video";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var other = scope.AddEntry("Existing recording", "another-video");
        var source = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = videoId,
            InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Matched, TrackId = other.TrackId
        };
        scope.Db.TrackObservations.Add(source);
        scope.Entry.TrackId = null;
        scope.Entry.TrackObservation = source;
        scope.Entry.SourceService = "youtube";
        var receipt = new PlaylistSyncItem(null, source.Id, videoId, "youtube",
            PlaylistDestinationBinding.From(scope.Link, scope.Entry) with { ObservationTrackId = null })
        {
            RemoteItemId = "item-0"
        };
        scope.Link.BaselineJson = new PlaylistSyncBaseline([receipt]).Serialize();
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        scope.Link.PendingWriteJson = new PlaylistSyncBaseline([])
        {
            TrackWrite = new([videoId, "old-video"], [videoId], [])
            {
                Edit = pinned ? new(account, scope.Link.Id, scope.Link.ServicePlaylistId,
                    ["item-0", "item-1"], [], [new(1, null)]) : null
            }
        }.Serialize();
        await scope.Db.SaveChangesAsync();

        var raw = new PlaylistRemoteTrack(videoId, null, null, "Duplicate", 0, RemoteItemId: "item-0");
        var read = () => PlaylistDestinationReadBindings.BindReadAsync(scope.Db, account, "youtube",
            scope.Link.ServicePlaylistId, [raw], default, syncingMappingId: syncingMapping ? scope.Link.Id : null);
        if (diagnostic is not null)
        {
            Assert.Equal(diagnostic, (await Assert.ThrowsAsync<PlatformApiException>(read)).DiagnosticReason);
            return;
        }

        var slot = Assert.Single(await read());
        Assert.Null(slot.TrackId);
        Assert.Null(slot.ObservationId);
        Assert.Null(slot.DestinationBinding);
        Assert.Equal(new PlaylistHeldMatch(receipt, PlaylistSyncIssue.DuplicateMatch, other.TrackId), slot.ReadScope?.Held);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyProofUpgrade_RejectsAmbiguousRemovedEntryOnlyInTheSameScope(bool removedProofIsScoped)
    {
        const string videoId = "historical-export";
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var existing = scope.Entry;
        var legacyReceipt = new PlaylistSyncItem(existing.TrackId, existing.TrackObservationId, videoId, "youtube");
        scope.Link.BaselineJson = new PlaylistSyncBaseline([legacyReceipt]).Serialize();
        var removed = new PlaylistEntry { Id = Guid.NewGuid() };
        var removedProof = PlaylistMatchingProgress.Create(scope.Link, removed, videoId);
        if (!removedProofIsScoped)
            removedProof = removedProof with { Scope = removedProof.Scope! with { MappingId = Guid.NewGuid() } };
        scope.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
        {
            [existing.Id] = PlaylistMatchingProgress.Create(scope.Link, existing, videoId),
            [removed.Id] = removedProof
        });
        await scope.Db.SaveChangesAsync();

        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, "account");
        var raw = new PlaylistRemoteTrack(videoId, null, null, "Historical export", 0);
        var read = () => PlaylistDestinationReadBindings.BindAsync(scope.Db, scope.Link, account,
            [PlaylistSyncItem.From(raw, "youtube")], default, acknowledged: [legacyReceipt], rawRead: [raw]);
        if (removedProofIsScoped)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(read);
            Assert.Equal("binding.protected_export_unverified", error.DiagnosticReason);
            return;
        }

        var bound = Assert.Single(await read());
        Assert.Equal(PlaylistDestinationBinding.From(scope.Link, existing), bound.DestinationBinding);
    }
}
