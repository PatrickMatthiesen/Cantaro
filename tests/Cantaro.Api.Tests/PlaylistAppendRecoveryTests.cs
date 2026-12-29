using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistAppendRecoveryTests : PlaylistUnmatchedReviewTestBase
{
    private const string BeforeRevision = "before";
    private const string AfterRevision = "after";
    private const string HeldId = "held-track";
    private const string AddedId = "added-track";
    private const long LocalRevision = 17;

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", false)]
    [InlineData("youtube", true)]
    public void Verify_ExactPrefixAndSuffixProveAppendAfterReload(string service, bool confirmed)
    {
        var proof = new Proof(service);
        var pending = proof.Pending;
        if (confirmed)
        {
            var write = pending.TrackWrite!;
            var confirmation = service == "youtube" ? proof.After.Tracks[^1].RemoteItemId : AfterRevision;
            pending = pending with { TrackWrite = write with { Append = write.Append! with { Confirmation = confirmation } } };
        }
        pending = Reload(pending);

        AssertIntent(pending, proof.Link, proof.Account, proof.Before, proof.Addition, LocalRevision);
        var recovered = Assert.IsType<PlaylistSyncBaseline>(
            PlaylistAppendPlan.Verify(proof.Link, proof.Account, Reload(proof.Baseline), pending, proof.After));
        Assert.Equal(AfterRevision, recovered.ProviderRevision);
        Assert.Equal(proof.Baseline.Items.Append(proof.Addition with { RemoteItemId = proof.After.Tracks[^1].RemoteItemId }),
            recovered.Items);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public void Verify_UnchangedOriginalRequiresAnUnconfirmedRejection(string service)
    {
        var proof = new Proof(service);
        var baseline = Reload(proof.Baseline with { PreserveRepeatedItems = true });
        var write = proof.Pending.TrackWrite!;
        var append = write.Append! with { Rejected = true };
        var rejected = Reload(proof.Pending with { TrackWrite = write with { Append = append } });
        var confirmed = Reload(proof.Pending with
        {
            TrackWrite = write with { Append = append with { Confirmation = "confirmation" } }
        });
        var (held, opaque, other) = (proof.Before.Tracks[0], proof.Before.Tracks[1], proof.Before.Tracks[2]);

        Assert.Equal(baseline.Serialize(), Verify(rejected, proof.Before)?.Serialize());
        Assert.Null(Verify(Reload(proof.Pending), proof.Before));
        Assert.Null(Verify(confirmed, proof.Before));
        Assert.Null(Verify(rejected, proof.Before with { Revision = AfterRevision }));
        Assert.Null(Verify(rejected, proof.Before with { IsComplete = false }));
        Assert.Null(Verify(rejected, WithTracks(proof.Before, held with { ExternalId = "different-track" }, opaque, other)));
        Assert.Null(Verify(rejected, WithTracks(proof.Before, held, opaque with { IsAvailable = true }, other)));
        if (service == "youtube")
            Assert.Null(Verify(rejected, WithTracks(proof.Before, held, opaque with { RemoteItemId = "different-slot" }, other)));

        PlaylistSyncBaseline? Verify(PlaylistSyncBaseline pending, PlaylistRemoteSnapshot snapshot)
            => PlaylistAppendPlan.Verify(proof.Link, proof.Account, baseline, pending, snapshot);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public void Verify_RejectsWrongMappingPlaylistOrAccount(string service)
    {
        var proof = new Proof(service);
        var pending = Reload(proof.Pending);
        var otherMapping = Link(service);
        otherMapping.PlaylistId = proof.Link.PlaylistId;
        otherMapping.ServicePlaylistId = proof.Link.ServicePlaylistId;
        Assert.Null(PlaylistAppendPlan.Verify(otherMapping, proof.Account, proof.Baseline, pending, proof.After));
        foreach (var otherAccount in new[]
        {
            proof.Account with { UserId = proof.Account.UserId + 1 },
            proof.Account with { ConnectedServiceAccountId = proof.Account.ConnectedServiceAccountId + 1 },
            proof.Account with { ExpectedExternalAccountId = "other-account" }
        })
            Assert.Null(proof.Verify(pending, proof.After, otherAccount));

        Assert.Null(proof.Verify(pending, proof.After with { Id = "other-playlist" }));
        var wrongBinding = proof.Addition.DestinationBinding! with { PlaylistId = Guid.NewGuid() };
        Assert.Null(proof.Verify(pending with { Items = [proof.Addition with { DestinationBinding = wrongBinding }] }, proof.After));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public void Verify_RejectsChangedPrefixAndUnprovenSuffix(string service)
    {
        var proof = new Proof(service);
        var pending = Reload(proof.Pending);
        var (held, opaque, other, added) = (proof.After.Tracks[0], proof.After.Tracks[1], proof.After.Tracks[2], proof.After.Tracks[3]);
        var write = pending.TrackWrite!;
        var wrongConfirmation = pending with
        {
            TrackWrite = write with { Append = write.Append! with { Confirmation = "different-confirmation" } }
        };

        Assert.Null(proof.Verify(pending, WithTracks(proof.After, held with { ExternalId = "different-track" }, opaque, other, added)));
        Assert.Null(proof.Verify(pending, WithTracks(proof.After, other, opaque, held, added)));
        Assert.Null(proof.Verify(pending, WithTracks(proof.After, held, Slot(service, "replacement-track", 1), other, added)));
        Assert.Null(proof.Verify(pending, WithTracks(proof.After, held, other, opaque, added)));
        Assert.NotNull(proof.Verify(pending, WithTracks(proof.After, held, opaque, other, added,
            Slot(service, "unexpected-track", 4))));
        Assert.Null(proof.Verify(pending, proof.Before));
        Assert.Null(proof.Verify(pending, proof.After with { IsComplete = false }));
        Assert.Null(proof.Verify(pending, proof.After with { Revision = null }));
        Assert.Null(proof.Verify(Reload(wrongConfirmation), proof.After));

        if (service == "youtube")
        {
            // An opaque replacement can retain the same video identity but get a different playlist item ID.
            Assert.Null(proof.Verify(pending, WithTracks(proof.After, held, opaque with { RemoteItemId = "replacement-slot" }, other, added)));
            Assert.Null(proof.Verify(pending, WithTracks(proof.After, held, opaque, other, added with { RemoteItemId = null })));
        }
        else
        {
            Assert.Null(proof.Verify(pending, proof.After with { Revision = BeforeRevision }));
        }
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public void Verify_RejectsMalformedPersistedIntent(string service)
    {
        var proof = new Proof(service);
        var pending = proof.Pending;
        var write = pending.TrackWrite!;
        var append = write.Append!;

        PlaylistSyncBaseline[] malformed =
        [
            pending with { TrackWrite = null },
            pending with { TrackWrite = write with { Append = null } },
            pending with { TrackWrite = write with { Target = write.Before } },
            pending with { TrackWrite = write with { Unavailable = [] } },
            pending with { TrackWrite = write with { Append = append with { SlotIds = [] } } },
            pending with { TrackWrite = write with { Append = append with { UnavailablePositions = [0] } } },
            pending with { Items = [] },
            pending with { Items = [proof.Addition with { DestinationBinding = null }] },
            pending with { Items = [proof.Addition with { TrackId = null }] },
            pending with { Items = [proof.Addition with { ExternalId = HeldId }] }
        ];
        Assert.All(malformed, invalid => Assert.Null(proof.Verify(Reload(invalid), proof.After)));
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", false)]
    [InlineData("youtube", true)]
    public Task Sync_LostAppendResponseUsesFreshReadWithoutReplayingMutation(string service, bool ambiguous)
        => AssertAppendAsync(service, ambiguous ? AppendOutcome.Ambiguous : AppendOutcome.LostResponse, postgres: false);

    [Theory]
    [InlineData("spotify", 401, RejectionRead.Applied)]
    [InlineData("spotify", 401, RejectionRead.Original)]
    [InlineData("spotify", 429, RejectionRead.Applied)]
    [InlineData("spotify", 429, RejectionRead.Original)]
    [InlineData("youtube", 401, RejectionRead.Applied)]
    [InlineData("youtube", 401, RejectionRead.Original)]
    [InlineData("youtube", 429, RejectionRead.Applied)]
    [InlineData("youtube", 429, RejectionRead.Original)]
    [InlineData("spotify", 429, RejectionRead.ChangedRevision)]
    [InlineData("youtube", 429, RejectionRead.ChangedSlot)]
    public async Task Sync_RejectedAppendRequiresFreshEvidenceAfterBackoff(string service, int statusCode, RejectionRead result)
    {
        await using var scope = await Scope.CreateAsync(service, relational: true);
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, scope.Link.ExternalAccountId);
        var addedEntry = AddVerifiedEntry(scope);
        AddVerifiedDestination(scope, scope.Entry, HeldId);
        var firstSlot = Slot(service, HeldId, 0);
        var firstReceipt = Receipt(scope.Link, scope.Entry, firstSlot);
        var original = new PlaylistRemoteSnapshot(scope.Link.ServicePlaylistId, scope.Playlist.Name,
            [WithReceipt(firstSlot, firstReceipt)], BeforeRevision);
        var addition = Slot(service, AddedId, 1);
        var additionReceipt = Receipt(scope.Link, addedEntry, addition);
        scope.Link.BaselineName = scope.Playlist.Name;
        scope.Link.BaselineJson = new PlaylistSyncBaseline([firstReceipt], BeforeRevision).Serialize();
        scope.Playlist.SyncRevision = LocalRevision;
        await scope.Db.SaveChangesAsync();

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var rateLimited = statusCode == 429;
        var retryDelay = rateLimited ? TimeSpan.FromMinutes(7) : TimeSpan.FromMinutes(2);
        var rejection = new PlatformApiException(rateLimited ? "rate_limited" : "unauthorized",
            "The provider rejected the append.", statusCode, retryAfter: rateLimited ? retryDelay : null);
        var provider = new RecoveryProvider(scope, account, original, WithReceipt(addition, additionReceipt), loseResponse: false)
        {
            FirstAppendRejection = rejection,
            ApplyBeforeRejection = result == RejectionRead.Applied
        };

        var failed = await RunFreshSyncAsync(scope, provider, clock);
        var request = Assert.Single(provider.Appends);
        var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(request.PendingWriteJson));
        AssertIntent(pending, scope.Link, account, original, additionReceipt, LocalRevision);
        var write = pending.TrackWrite!;
        Assert.Null(write.Append!.Confirmation);
        Assert.False(write.Append.Rejected);
        var rejected = pending with { TrackWrite = write with { Append = write.Append with { Rejected = true } } };
        Assert.Equal(rejected.Serialize(), failed.PendingWriteJson);
        var failedBaseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(scope.Db, failed, default));
        Assert.Equal(BeforeRevision, failedBaseline.ProviderRevision);
        Assert.Equal(firstReceipt, Assert.Single(failedBaseline.Items));
        Assert.Equal(rateLimited ? "rate_limited" : "error", failed.LastSyncStatus);
        Assert.Equal(clock.GetUtcNow() + retryDelay, failed.NextAttemptAt);
        Assert.Equal(result == RejectionRead.Applied ? 2 : 1, provider.Remote.Tracks.Count);

        var captures = provider.Captures;
        clock.Advance(retryDelay - TimeSpan.FromSeconds(1));
        var waiting = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
        Assert.Equal(captures, provider.Captures);
        Assert.Single(provider.Appends);
        Assert.Equal(failed.PendingWriteJson, waiting.PendingWriteJson);

        provider.Remote = result switch
        {
            RejectionRead.ChangedRevision => original with { Revision = "changed" },
            RejectionRead.ChangedSlot => WithTracks(original, original.Tracks[0] with { RemoteItemId = "replacement-slot" }),
            _ => provider.Remote
        };
        var beforeRetry = provider.Remote;
        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
        Assert.True(provider.Captures > captures);
        Assert.Equal(0, provider.Replacements);

        if (result is RejectionRead.ChangedRevision or RejectionRead.ChangedSlot)
        {
            Assert.Single(provider.Appends);
            Assert.Same(beforeRetry, provider.Remote);
            Assert.Equal(failed.PendingWriteJson, recovered.PendingWriteJson);
            Assert.Equal(failed.BaselineJson, recovered.BaselineJson);
            Assert.Equal(PlaylistSyncIssue.WriteUncertain, recovered.LastSyncIssueCode);
            return;
        }

        if (result == RejectionRead.Original)
        {
            Assert.Equal(2, provider.Appends.Count);
            var retry = provider.Appends[1];
            Assert.NotEqual(request.SourceGeneration, retry.SourceGeneration);
            Assert.Equal(request.PendingWriteJson, retry.PendingWriteJson);
            Assert.Equal(BeforeRevision, retry.Expected.Revision);
            Assert.Equal(original.Tracks.Select(PositionAndIdentity), retry.Expected.Tracks.Select(PositionAndIdentity));
        }
        else Assert.Single(provider.Appends);

        Assert.Equal("success", recovered.LastSyncStatus);
        Assert.Null(recovered.PendingWriteJson);
        Assert.Equal(new[] { HeldId, AddedId }, provider.Remote.Tracks.Select(slot => slot.ExternalId));
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(scope.Db, recovered, default));
        Assert.Equal(AfterRevision, baseline.ProviderRevision);
        Assert.Equal(new[] { firstReceipt, additionReceipt }, baseline.Items);
    }

    [PostgresTheory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public Task Sync_PostgresVerifiesAnOrdinaryAppendAndDoesNotReplayIt(string service)
        => AssertAppendAsync(service, AppendOutcome.Confirmed, postgres: true);

    [PostgresTheory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public Task Sync_PostgresRecoversALostAppendWithoutReplayingIt(string service)
        => AssertAppendAsync(service, AppendOutcome.LostResponse, postgres: true);

    [PostgresTheory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public Task Sync_PostgresRejectsANewerGenerationDuringTheIntentUpdate(string service)
        => AssertAppendAsync(service, AppendOutcome.StaleGeneration, postgres: true);

    private enum AppendOutcome { Confirmed, LostResponse, Ambiguous, StaleGeneration }
    public enum RejectionRead { Original, Applied, ChangedRevision, ChangedSlot }

    private static async Task AssertAppendAsync(string service, AppendOutcome outcome, bool postgres)
    {
        await using var scope = await Scope.CreateAsync(service, relational: !postgres, postgres: postgres);
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, scope.Link.ExternalAccountId);
        var addedEntry = AddVerifiedEntry(scope);
        var firstSlot = Slot(service, HeldId, 0);
        var firstReceipt = Receipt(scope.Link, scope.Entry, firstSlot);
        var ambiguous = outcome == AppendOutcome.Ambiguous;
        var loseResponse = outcome == AppendOutcome.LostResponse || ambiguous;
        var heldIssue = loseResponse
            ? service == "spotify" ? PlaylistSyncIssue.RecordingConflict : PlaylistSyncIssue.DuplicateMatch
            : null;
        if (heldIssue is not null)
        {
            firstSlot = firstSlot with
            {
                ReadScope = new PlaylistReadScope(account.UserId, account.ConnectedServiceAccountId, scope.Link.ExternalAccountId,
                    service, scope.Link.ServicePlaylistId, firstReceipt.DestinationBinding!.ObservationTrackId)
                {
                    Held = new PlaylistHeldMatch(firstReceipt, heldIssue, null)
                }
            };
        }
        else
        {
            AddVerifiedDestination(scope, scope.Entry, HeldId);
            firstSlot = WithReceipt(firstSlot, firstReceipt);
        }
        PlaylistRemoteTrack[] prefix = heldIssue is not null && service == "youtube" ? [firstSlot, OpaqueSlot(service, 1)] : [firstSlot];
        var original = new PlaylistRemoteSnapshot(scope.Link.ServicePlaylistId, scope.Playlist.Name, prefix,
            BeforeRevision, UnavailableItemCount: prefix.Count(slot => !slot.IsAvailable));
        scope.Link.BaselineName = scope.Playlist.Name;
        scope.Link.BaselineJson = new PlaylistSyncBaseline([firstReceipt], BeforeRevision).Serialize();
        scope.Playlist.SyncRevision = LocalRevision;
        await scope.Db.SaveChangesAsync();

        var initialEntries = await ReadEntryState(scope.Db).ToArrayAsync();
        var initialObservations = await ReadObservationState(scope.Db).ToArrayAsync();
        var addition = Slot(service, AddedId, prefix.Length);
        var additionReceipt = Receipt(scope.Link, addedEntry, addition);
        var provider = new RecoveryProvider(scope, account, original, WithReceipt(addition, additionReceipt), loseResponse);
        if (outcome == AppendOutcome.StaleGeneration)
        {
            var replace = new ReplaceGenerationBeforeIntentUpdate(scope);
            var rejected = await RunFreshSyncAsync(replace);
            Assert.NotEqual(Guid.Empty, replace.Generation);
            Assert.Equal(("error", "playlist_changed"), (rejected.LastSyncStatus, rejected.LastSyncIssueCode));
            Assert.Null(rejected.PendingWriteJson);
            Assert.Empty(provider.Appends);
            Assert.Equal(0, provider.Replacements);
            Assert.Equal(original, provider.Remote);
            await using var inspection = scope.NewContext();
            var rejectedSource = await inspection.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();
            Assert.Equal((replace.Generation, BeforeRevision), (rejectedSource.Generation, rejectedSource.ProviderRevision));
        }

        var first = await RunFreshSyncAsync();
        Assert.True(provider.Appends.Count == 1, $"Expected one append. Sync status '{first.LastSyncStatus}'. {first.LastError}");
        var request = Assert.Single(provider.Appends);
        Assert.Equal(account, request.Account);
        Assert.Equal(scope.Link.ServicePlaylistId, request.PlaylistId);
        Assert.Equal([AddedId], request.Additions);
        Assert.Equal(BeforeRevision, request.Expected.Revision);
        Assert.Equal(original.Tracks.Select(PositionAndIdentity), request.Expected.Tracks.Select(PositionAndIdentity));
        var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(request.PendingWriteJson));
        Assert.Equal(LocalRevision, request.LocalRevision);
        AssertIntent(pending, scope.Link, account, original, additionReceipt, LocalRevision);
        Assert.Null(pending.TrackWrite!.Append!.Confirmation);
        Assert.Equal(prefix.Append(addition).Select(PositionAndIdentity), provider.Remote.Tracks.Select(PositionAndIdentity));
        Assert.Equal(0, provider.Replacements);

        var previousGeneration = request.SourceGeneration;
        if (loseResponse)
        {
            Assert.Equal(request.PendingWriteJson, first.PendingWriteJson);
            var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(scope.Db, first, default));
            Assert.Equal(BeforeRevision, baseline.ProviderRevision);
            Assert.Equal(firstReceipt, Assert.Single(baseline.Items));
        }
        else
        {
            var confirmed = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(provider.VerificationIntent));
            AssertIntent(confirmed, scope.Link, account, original, additionReceipt, LocalRevision);
            Assert.Equal(service == "youtube" ? addition.RemoteItemId : AfterRevision, confirmed.TrackWrite!.Append!.Confirmation);
            previousGeneration = await AssertSavedStateAsync(first, previousGeneration);
        }

        if (ambiguous)
            provider.AddConcurrentOpaqueSlot();
        provider.ReadTemporarilyUnavailable = false;
        var finalRemote = provider.Remote.Tracks.Select(PositionAndIdentity).ToArray();
        for (var pass = 0; pass < 2; pass++)
        {
            var previousCaptures = provider.Captures;
            var saved = await RunFreshSyncAsync();
            Assert.True(provider.Captures > previousCaptures);
            Assert.Single(provider.Appends);
            Assert.Equal(0, provider.Replacements);
            Assert.Equal(finalRemote, provider.Remote.Tracks.Select(PositionAndIdentity));
            previousGeneration = await AssertSavedStateAsync(saved, previousGeneration);
        }

        async Task<Guid> AssertSavedStateAsync(ServicePlaylistMapping saved, Guid priorGeneration)
        {
            await using var inspection = scope.NewContext();
            Assert.Equal(initialEntries, await ReadEntryState(inspection).ToArrayAsync());
            Assert.Equal(initialObservations, await ReadObservationState(inspection).ToArrayAsync());
            var source = await inspection.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();
            Assert.NotEqual(Guid.Empty, source.Generation);
            Assert.NotEqual(priorGeneration, source.Generation);
            Assert.Equal((provider.Remote.Revision, provider.Remote.Tracks.Count), (source.ProviderRevision, source.OccurrenceCount));
            var slots = await inspection.PlaylistSourceOccurrences.AsNoTracking().OrderBy(slot => slot.Position).ToArrayAsync();
            Assert.Equal(provider.Remote.Tracks.Select(PositionAndIdentity),
                slots.Select(slot => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId)));
            var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(scope.Db, saved, default));
            Assert.Equal(firstReceipt, baseline.Items[0]);
            if (ambiguous)
            {
                Assert.Equal(request.PendingWriteJson, saved.PendingWriteJson);
                Assert.Equal(PlaylistSyncIssue.WriteUncertain, saved.LastSyncIssueCode);
                Assert.Single(baseline.Items);
            }
            else
            {
                Assert.Equal((scope.Entry.Id, heldIssue), (slots[0].EntryId, slots[0].IssueCode));
                Assert.Equal(addedEntry.Id, slots[^1].EntryId);
                Assert.Null(saved.PendingWriteJson);
                Assert.Equal(heldIssue is null ? "success" : "partial", saved.LastSyncStatus);
                Assert.Equal(heldIssue, saved.LastSyncIssueCode);
                Assert.Equal(AfterRevision, baseline.ProviderRevision);
                Assert.Equal(additionReceipt, Assert.Single(baseline.Items.Skip(1)));
            }
            return source.Generation;
        }

        Task<ServicePlaylistMapping> RunFreshSyncAsync(params IInterceptor[] interceptors)
            => PlaylistAppendRecoveryTests.RunFreshSyncAsync(scope, provider, TimeProvider.System, interceptors: interceptors);
    }

    private static PlaylistEntry AddVerifiedEntry(Scope scope)
    {
        var entry = scope.AddEntry("Independent track", "independent-source");
        entry.TrackObservation!.SourceType = scope.Link.Service == "youtube" ? "spotify" : "youtube";
        AddVerifiedDestination(scope, entry, AddedId);
        return entry;
    }

    private static async Task<ServicePlaylistMapping> RunFreshSyncAsync<TProvider>(Scope scope, TProvider provider,
        TimeProvider clock, bool scheduled = false, params IInterceptor[] interceptors)
        where TProvider : IPlaylistSyncProvider, IPlaylistWriter
    {
        await using (var db = scope.NewContext(interceptors))
        {
            var coordinator = new PlaylistSyncCoordinator(db, [provider], [provider], clock,
                NullLogger<PlaylistSyncCoordinator>.Instance);
            if (scheduled)
                await coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, automaticEnabled: false, default);
            else
                await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, scope.Link.Service, default);
        }
        await using var inspection = scope.NewContext();
        Assert.Null(await inspection.Playlists.Select(playlist => playlist.SyncLeaseId).SingleAsync());
        return await inspection.ServicePlaylistMappings.AsNoTracking().SingleAsync();
    }

    private sealed class ReplaceGenerationBeforeIntentUpdate(Scope scope) : DbCommandInterceptor
    {
        public Guid Generation { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // Advance the generation after the preflight read and before the conditional UPDATE.
            if (Generation == Guid.Empty && command.CommandText.StartsWith("UPDATE \"ServicePlaylistMappings\"", StringComparison.Ordinal)
                && command.CommandText.Contains("SET \"PendingWriteJson\"", StringComparison.Ordinal))
            {
                await using var competing = scope.NewContext();
                Generation = Guid.NewGuid();
                Assert.Equal(1, await competing.PlaylistSourceSnapshots.Where(row => row.MappingId == scope.Link.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Generation, Generation), cancellationToken));
            }
            return result;
        }
    }

    private static void AssertIntent(PlaylistSyncBaseline pending, ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistRemoteSnapshot before, PlaylistSyncItem addition, long revision)
    {
        var write = Assert.IsType<PlaylistTrackWrite>(pending.TrackWrite);
        var append = Assert.IsType<PlaylistAppendCheckpoint>(write.Append);
        Assert.Equal((account, link.Id, link.ServicePlaylistId, revision),
            (append.Account, append.MappingId, append.PlaylistId, append.LocalRevision));
        Assert.Equal(before.Revision, pending.ProviderRevision);
        var item = Assert.Single(pending.Items);
        Assert.Equal((addition.TrackId, addition.ObservationId, addition.ExternalId, addition.Service, addition.DestinationBinding),
            (item.TrackId, item.ObservationId, item.ExternalId, item.Service, item.DestinationBinding));
        Assert.Equal(before.Tracks.Select(slot => slot.ExternalId), write.Before);
        Assert.Equal(write.Before.Append(addition.ExternalId!), write.Target);
        Assert.Equal(before.Tracks.Select(slot => slot.RemoteItemId), append.SlotIds);
        Assert.Equal(before.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.Position), append.UnavailablePositions);
        Assert.Equal(before.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.ExternalId), write.Unavailable);
    }

    private static PlaylistSyncBaseline Reload(PlaylistSyncBaseline baseline)
        => Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(baseline.Serialize()));

    private static ServicePlaylistMapping Link(string service) => new()
    {
        Id = Guid.NewGuid(), UserId = 42, PlaylistId = Guid.NewGuid(), ConnectedServiceAccountId = 51,
        Service = service, ExternalAccountId = "account", ServicePlaylistId = "playlist", SyncMode = "bidirectional"
    };

    private static PlaylistRemoteTrack Slot(string service, string externalId, int position, bool available = true)
        => new(externalId, null, null, "", position, available, RemoteItemId: service == "youtube" ? $"slot-{position}" : null);

    private static PlaylistRemoteTrack OpaqueSlot(string service, int position)
        => Slot(service, service == "youtube" ? $"!unavailable:slot-{position}" : $"!unavailable:{position}", position, available: false);

    private static PlaylistRemoteSnapshot WithTracks(PlaylistRemoteSnapshot snapshot, params PlaylistRemoteTrack[] tracks)
        => snapshot with
        {
            Tracks = tracks.Select((slot, position) => slot with { Position = position }).ToArray(),
            UnavailableItemCount = tracks.Count(slot => !slot.IsAvailable)
        };

    private static (int Position, string? ExternalId, bool IsAvailable, string? RemoteItemId) PositionAndIdentity(PlaylistRemoteTrack slot)
        => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId);

    private static PlaylistSyncItem Receipt(ServicePlaylistMapping link, PlaylistEntry entry, PlaylistRemoteTrack slot)
        => new(entry.TrackId, entry.TrackObservationId, slot.ExternalId, link.Service, PlaylistDestinationBinding.From(link, entry))
        {
            RemoteItemId = slot.RemoteItemId
        };

    private static PlaylistRemoteTrack WithReceipt(PlaylistRemoteTrack slot, PlaylistSyncItem receipt)
        => slot with { TrackId = receipt.TrackId, ObservationId = receipt.ObservationId, DestinationBinding = receipt.DestinationBinding };

    private sealed class Proof
    {
        public Proof(string service)
        {
            Link = PlaylistAppendRecoveryTests.Link(service);
            Account = new(Link.UserId, Link.ConnectedServiceAccountId, Link.ExternalAccountId);
            var held = Slot(service, HeldId, 0);
            var other = Slot(service, "other-track", 2);
            var added = Slot(service, AddedId, 3);
            Before = new(Link.ServicePlaylistId, "Playlist", [held, OpaqueSlot(service, 1), other],
                BeforeRevision, UnavailableItemCount: 1);
            After = WithTracks(Before with { Revision = AfterRevision }, [.. Before.Tracks, added]);
            Baseline = new([Receipt(Link, NewEntry(), held), Receipt(Link, NewEntry(), other)], BeforeRevision);
            Addition = Receipt(Link, NewEntry(), added) with { RemoteItemId = null };
            Pending = PlaylistAppendPlan.Prepare(Link, Account, Before, LocalRevision, [Addition]);
        }

        public ServicePlaylistMapping Link { get; }
        public PlatformAccountContext Account { get; }
        public PlaylistSyncBaseline Baseline { get; }
        public PlaylistSyncItem Addition { get; }
        public PlaylistSyncBaseline Pending { get; }
        public PlaylistRemoteSnapshot Before { get; }
        public PlaylistRemoteSnapshot After { get; }

        public PlaylistSyncBaseline? Verify(PlaylistSyncBaseline pending, PlaylistRemoteSnapshot after,
            PlatformAccountContext? account = null)
            => PlaylistAppendPlan.Verify(Link, account ?? Account, Baseline, pending, after);

        private PlaylistEntry NewEntry()
            => new() { Id = Guid.NewGuid(), TrackId = Guid.NewGuid(), OwnerUserId = Link.UserId, PlaylistId = Link.PlaylistId };
    }

    private sealed class RecoveryProvider(Scope scope, PlatformAccountContext account,
        PlaylistRemoteSnapshot original, PlaylistRemoteTrack addition, bool loseResponse)
        : IPlaylistSyncProvider, IPlaylistAppendWriter, IPlaylistSnapshotSource
    {
        private bool _verifyAppend;

        public string PlatformId => scope.Link.Service;
        public PlaylistRemoteSnapshot Remote { get; set; } = original;
        public int Captures { get; private set; }
        public int Replacements { get; private set; }
        public bool ReadTemporarilyUnavailable { get; set; }
        public PlatformApiException? FirstAppendRejection { get; init; }
        public bool ApplyBeforeRejection { get; init; }
        public string? VerificationIntent { get; private set; }
        public List<AppendRequest> Appends { get; } = [];

        public sealed record AppendRequest(PlatformAccountContext Account, string PlaylistId, string[] Additions,
            PlaylistRemoteSnapshot Expected, string? PendingWriteJson, long LocalRevision, Guid SourceGeneration);

        public async Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext requestedAccount, string playlistId, CancellationToken ct)
        {
            Assert.Equal(account, requestedAccount);
            Assert.Equal(Remote.Id, playlistId);
            await using var observer = scope.NewContext();
            Assert.NotNull(await observer.Playlists.Select(playlist => playlist.SyncLeaseId).SingleAsync(ct));
            Captures++;
            if (ReadTemporarilyUnavailable) throw new HttpRequestException("Temporary read failure after append.");
            if (_verifyAppend)
            {
                VerificationIntent = await observer.ServicePlaylistMappings.Select(link => link.PendingWriteJson).SingleAsync(ct);
                _verifyAppend = false;
            }

            var snapshot = Remote;
            var membership = snapshot with
            {
                Tracks = snapshot.Tracks.Select(slot => slot with
                {
                    ReadScope = null, DestinationBinding = null, TrackId = null, ObservationId = null
                }).ToArray()
            };
            return new(new PlaylistReadAccount(account, PlatformId, scope.Link.ExternalAccountId, TokenVersion: 0), membership,
                (mappingId, _) =>
                {
                    Assert.Equal(scope.Link.Id, mappingId);
                    return Task.FromResult(snapshot);
                });
        }

        public async Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext requestedAccount, string playlistId, CancellationToken ct)
        {
            var captured = await CaptureAsync(requestedAccount, playlistId, ct);
            return await captured.MaterializeAsync(scope.Link.Id, ct);
        }

        public async Task<string> AppendAsync(PlatformAccountContext requestedAccount, string playlistId,
            IReadOnlyList<string> additions, PlaylistRemoteSnapshot expected, CancellationToken ct,
            Func<CancellationToken, Task>? beforeSend = null)
        {
            Assert.NotNull(beforeSend);
            await beforeSend(ct);
            // Observe the committed intent from a separate context before simulating the HTTP mutation.
            await using var observer = scope.NewContext();
            var intent = await observer.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            var playlist = await observer.Playlists.AsNoTracking().SingleAsync(ct);
            Assert.NotNull(playlist.SyncLeaseId);
            Assert.NotNull(intent.PendingWriteJson);
            var source = await observer.PlaylistSourceSnapshots.AsNoTracking().SingleAsync(ct);
            Assert.NotEqual(Guid.Empty, source.Generation);
            Assert.Equal((expected.Revision, expected.Tracks.Count), (source.ProviderRevision, source.OccurrenceCount));
            Appends.Add(new(requestedAccount, playlistId, additions.ToArray(), expected, intent.PendingWriteJson,
                playlist.SyncRevision, source.Generation));

            Assert.Equal(addition.ExternalId, Assert.Single(additions));
            var rejection = Appends.Count == 1 ? FirstAppendRejection : null;
            if (rejection is null || ApplyBeforeRejection)
                Remote = WithTracks(Remote with { Revision = AfterRevision }, [.. Remote.Tracks, addition]);
            if (rejection is not null) throw rejection;
            if (loseResponse)
            {
                ReadTemporarilyUnavailable = true;
                throw new HttpRequestException("The response was lost after the platform committed the append.");
            }
            _verifyAppend = true;
            return PlatformId == "youtube" ? addition.RemoteItemId! : AfterRevision;
        }

        public void AddConcurrentOpaqueSlot()
            => Remote = WithTracks(Remote with { Revision = "after-concurrent-edit" },
                [.. Remote.Tracks, OpaqueSlot(PlatformId, Remote.Tracks.Count)]);

        public Task<string?> ResolveAsync(PlatformAccountContext requestedAccount, PlaylistEntry entry, CancellationToken ct)
            => throw new InvalidOperationException("The independent addition already has verified destination evidence.");

        public Task ReconcileAsync(PlatformAccountContext requestedAccount, string playlistId, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            Replacements++;
            throw new InvalidOperationException("Protected playlist membership cannot be replaced.");
        }

        public Task ValidateDestinationAsync(PlatformAccountContext requestedAccount, string playlistId, CancellationToken ct)
            => Task.CompletedTask;

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext requestedAccount, CancellationToken ct)
            => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext requestedAccount, string playlistId, string name, CancellationToken ct)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext requestedAccount, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();

        public Task ValidateCreationAsync(PlatformAccountContext requestedAccount, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<string> CreatePlaylistAsync(PlatformAccountContext requestedAccount, string name, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
