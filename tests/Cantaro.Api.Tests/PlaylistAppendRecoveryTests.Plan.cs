using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistAppendRecoveryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Verify_SpotifyKeepsTheInsertionPointAcrossLostResponsesAndIndependentAdditions(int position)
    {
        var proof = new Proof("spotify");
        var before = WithTracks(proof.Before, proof.Before.Tracks[0], proof.Before.Tracks[2]);
        var added = proof.After.Tracks[^1];
        var pending = Reload(PlaylistAppendPlan.Prepare(proof.Link, proof.Account, before, LocalRevision,
            [proof.Addition], insertAt: position));
        var expected = before.Tracks.ToList();
        expected.Insert(position, added);
        Assert.Equal(expected.Select(item => item.ExternalId), pending.TrackWrite!.Target);
        expected.Insert(1, Slot("spotify", "phone", 1));
        var after = WithTracks(proof.After, [.. expected]);
        var verified = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(pending, after));
        var receipts = proof.Baseline.Items.ToList();
        receipts.Insert(position, proof.Addition);
        Assert.Equal(receipts, verified.Items);
        Assert.Null(proof.Verify(pending, WithTracks(proof.After, [.. before.Tracks, added])));
        Assert.Null(proof.Verify(pending, WithTracks(after, [.. after.Tracks, added])));
        foreach (var invalid in new int?[] { null, -1, 1 - position, before.Tracks.Count, int.MaxValue })
            Assert.Null(proof.Verify(WithCheckpoint(pending, pending.TrackWrite.Append! with { InsertAt = invalid }), after));
        Assert.Throws<PlatformApiException>(() => PlaylistAppendPlan.Prepare(proof.Link, proof.Account,
            proof.Before, LocalRevision, [proof.Addition], insertAt: position));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public void Verify_CombinedIntentChecksTheEntireEarlierEditBeforeAcceptingAnAddition(string service)
    {
        var proof = new Proof(service);
        var link = proof.Link;
        link.ConnectedServiceAccount = new()
        {
            Id = link.ConnectedServiceAccountId, Service = service, UserId = link.UserId,
            ExternalAccountId = link.ExternalAccountId, ConnectionState = "connected"
        };
        link.BaselineJson = proof.Baseline.Serialize();
        var before = WithTracks(proof.Before, proof.Before.Tracks[0], proof.Before.Tracks[2]);
        var edit = PlaylistEditCheckpoint.Prepare(link, proof.Account, before,
            new PlaylistSlotPlan([new(0, null)], [1], false));
        var edited = WithTracks(before with { Revision = "after-removal" }, before.Tracks[1]);
        var completed = edit.TrackWrite!.Edit! with { Completed = 1, LastRevision = service == "spotify" ? edited.Revision : null };
        var prior = edit with { TrackWrite = edit.TrackWrite with { Edit = completed } };
        link.PendingWriteJson = prior.Serialize();
        int? position = service == "spotify" ? 0 : null;
        var pending = Reload(PlaylistAppendPlan.Prepare(link, proof.Account, edited, LocalRevision,
            [proof.Addition], prior: prior, insertAt: position));
        var added = proof.After.Tracks[^1];
        var after = position is null ? WithTracks(proof.After, before.Tracks[1], added)
            : WithTracks(proof.After, added, before.Tracks[1]);
        var confirmed = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(pending, after));
        Assert.Equal(after.Tracks.Select(item => item.ExternalId), confirmed.Items.Select(item => item.ExternalId));
        var append = pending.TrackWrite!.Append!;
        var original = append.PriorEdits!;
        foreach (var invalid in new PlaylistAppliedEdits?[]
        {
            null, original with { Revision = "unrelated" }, original with { Before = ["other"] },
            original with { Edit = completed with { Completed = 0 } },
            original with { Edit = completed with { MappingId = Guid.NewGuid() } },
            original with { Edit = completed with { PlaylistId = "other" } },
            original with { Edit = completed with { Steps = [new(1, null)] } }
        })
            Assert.Null(proof.Verify(WithCheckpoint(pending, append with { PriorEdits = invalid }), after));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Verify_YouTubeUsesSlotsAcrossIndependentInsertionsAndOldVideoWithdrawal(bool losesVideoId)
    {
        var proof = new Proof("youtube");
        var (held, opaque, other, added) = (proof.After.Tracks[0], proof.After.Tracks[1], proof.After.Tracks[2], proof.After.Tracks[3]);
        var after = WithTracks(proof.After with { Name = "Renamed playlist" },
            Slot("youtube", "independent-first", 10), held with { Title = "Updated title" },
            opaque, added, other with
            {
                ExternalId = losesVideoId ? $"!unavailable:{other.RemoteItemId}" : other.ExternalId,
                IsAvailable = false
            },
            Slot("youtube", "independent-last", 11));

        var recovered = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(Reload(proof.Pending), after));
        Assert.Equal(AfterRevision, recovered.ProviderRevision);
        Assert.Equal(proof.Baseline.Items.Append(proof.Addition with { RemoteItemId = added.RemoteItemId }), recovered.Items);
        Assert.Null(proof.Verify(proof.Pending, WithTracks(after, [.. after.Tracks, added with { RemoteItemId = "duplicate-video" }])));
        Assert.Null(proof.Verify(proof.Pending, WithTracks(after, [.. after.Tracks, Slot("youtube", "independent", 12)
            with { RemoteItemId = other.RemoteItemId }])));
    }

    [Fact]
    public void Verify_SpotifyAcceptsDifferentSuccessorWithIndependentSongsAndShiftedOpaqueSlot()
    {
        var proof = new Proof("spotify");
        var (held, other, first) = (proof.After.Tracks[0], proof.After.Tracks[2], proof.After.Tracks[3]);
        var second = Slot("spotify", "added-second", 4);
        var secondReceipt = NewIntent(proof, second);
        var pending = PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision, [proof.Addition, secondReceipt]);
        var checkpoint = pending.TrackWrite!.Append! with { Confirmation = AfterRevision };
        pending = WithCheckpoint(pending, checkpoint);
        var next = proof.After with { Name = "Renamed playlist", Revision = "independent-revision" };
        var independent = Slot("spotify", "independent", 0);
        var after = WithTracks(next, independent, held with { Title = "Updated title" }, OpaqueSlot("spotify", 2),
            other, first, independent, second, independent);

        var recovered = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(pending, after));
        Assert.Equal(after.Revision, recovered.ProviderRevision);
        Assert.Equal(proof.Baseline.Items.Concat([proof.Addition, secondReceipt]), recovered.Items);
        Assert.Null(proof.Verify(pending, WithTracks(next, [.. proof.After.Tracks, second])));
        Assert.Null(proof.Verify(pending, WithTracks(after, after.Tracks.Where(slot => slot.ExternalId != second.ExternalId).ToArray())));
        Assert.Null(proof.Verify(pending, WithTracks(after, [.. after.Tracks, first])));
        Assert.Null(proof.Verify(pending, WithTracks(after, [.. after.Tracks, OpaqueSlot("spotify", after.Tracks.Count)])));
        Assert.Null(proof.Verify(WithCheckpoint(pending, checkpoint with { Confirmation = BeforeRevision }), after));
        Assert.Null(proof.Verify(WithCheckpoint(pending, checkpoint with { Confirmation = null, InsertedItemIds = [] }), after));
    }

    [Fact]
    public void Prepare_YouTubePersistsDistinctBatchIntentAndRetainsLegacySingleCheckpoint()
    {
        var proof = new Proof("youtube");
        var additions = Enumerable.Range(0, IYouTubeAppendBatchWriter.BatchSize)
            .Select(index => NewIntent(proof, Slot("youtube", $"new-video-{index}", 10 + index))).ToList();
        var batch = Reload(PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision, additions));
        var singleBatch = Reload(PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision,
            [proof.Addition], youtubeBatch: true));

        Assert.Empty(Assert.IsType<string[]>(batch.TrackWrite!.Append!.InsertedItemIds));
        Assert.Empty(Assert.IsType<string[]>(singleBatch.TrackWrite!.Append!.InsertedItemIds));
        Assert.Null(Reload(proof.Pending).TrackWrite!.Append!.InsertedItemIds);
        Assert.Equal(additions, batch.Items);
        Assert.Equal(proof.Before.Tracks.Select(slot => slot.ExternalId).Concat(additions.Select(item => item.ExternalId)),
            batch.TrackWrite.Target);
        Assert.Throws<PlatformApiException>(() => PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision,
            [.. additions, proof.Addition]));
        Assert.Throws<PlatformApiException>(() => PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision,
            additions.Take(additions.Count - 1).Append(
                proof.Addition with { ExternalId = additions[0].ExternalId }).ToList()));
    }

    [Fact]
    public void Verify_YouTubeBatchRecoversConfirmedAndOneLostReplyInCreationOrder()
    {
        var proof = new Proof("youtube");
        var (first, second, third) = BatchSlots(proof);
        var pending = BatchIntent(proof, first, second, third);
        var checkpoint = pending.TrackWrite!.Append! with { InsertedItemIds = [first.RemoteItemId!] };
        var confirmed = WithCheckpoint(pending, checkpoint);
        var independent = Slot("youtube", "concurrent", 30);
        var after = WithTracks(proof.After, independent, proof.Before.Tracks[0], proof.Before.Tracks[1],
            proof.Before.Tracks[2], second, first);

        Assert.Equal(checkpoint.InsertedItemIds, confirmed.TrackWrite!.Append!.InsertedItemIds);
        AssertRecovered(confirmed, after, first, second);
        AssertRecovered(WithCheckpoint(pending, checkpoint with { Rejected = true }), after, first, second);
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [.. after.Tracks, third])));
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [.. after.Tracks.Where(slot => slot.ExternalId != second.ExternalId), third])));
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [.. after.Tracks, second with { RemoteItemId = "other-second-slot" }])));
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [independent, second, .. proof.Before.Tracks, first])));

        var onlyConfirmed = WithTracks(proof.After, [.. proof.Before.Tracks, first]);
        Assert.Null(proof.Verify(confirmed, onlyConfirmed));
        var between = WithCheckpoint(pending, checkpoint with { BetweenInserts = true });
        AssertRecovered(between, onlyConfirmed, first);
        // A matching song added independently cannot be attributed to an unsent request.
        AssertRecovered(between, after, first);
        Assert.Null(proof.Verify(between, proof.Before));
        AssertRecovered(WithCheckpoint(pending, checkpoint with { Rejected = true }), onlyConfirmed, first);
        Assert.Null(proof.Verify(pending, onlyConfirmed with { Revision = null }));
        AssertRecovered(pending, onlyConfirmed, first);

        var fullCheckpoint = WithCheckpoint(pending, checkpoint with
        {
            InsertedItemIds = [first.RemoteItemId!, second.RemoteItemId!, third.RemoteItemId!]
        });
        Assert.Equal(new[] { first.RemoteItemId!, second.RemoteItemId!, third.RemoteItemId! },
            Assert.IsType<string[]>(fullCheckpoint.TrackWrite!.Append!.InsertedItemIds));
        AssertRecovered(fullCheckpoint, WithTracks(after, [.. after.Tracks, third]), first, second, third);

        void AssertRecovered(PlaylistSyncBaseline intent, PlaylistRemoteSnapshot snapshot, params PlaylistRemoteTrack[] slots)
        {
            var recovered = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(intent, snapshot));
            Assert.Equal(proof.Baseline.Items.Concat(intent.Items.Zip(slots,
                (item, slot) => item with { RemoteItemId = slot.RemoteItemId })), recovered.Items);
        }
    }

    [Fact]
    public void Verify_YouTubeBatchRejectsConflictingAndMalformedCheckpointEvidence()
    {
        var proof = new Proof("youtube");
        var (first, second, third) = BatchSlots(proof);
        var pending = BatchIntent(proof, first, second, third);
        var checkpoint = pending.TrackWrite!.Append!;
        var after = WithTracks(proof.After, [.. proof.Before.Tracks, first, second, third]);
        Assert.All(new[]
        {
            checkpoint with { InsertedItemIds = null },
            checkpoint with { InsertedItemIds = [], BetweenInserts = true },
            checkpoint with { InsertedItemIds = [first.RemoteItemId!], Rejected = true, BetweenInserts = true },
            checkpoint with { InsertedItemIds = [first.RemoteItemId!, first.RemoteItemId!] },
            checkpoint with { InsertedItemIds = [second.RemoteItemId!, first.RemoteItemId!] },
            checkpoint with { InsertedItemIds = [proof.Before.Tracks[0].RemoteItemId!] },
            checkpoint with { InsertedItemIds = [first.RemoteItemId!, "different-second-slot"] },
            checkpoint with { InsertedItemIds = [first.RemoteItemId!, second.RemoteItemId!, third.RemoteItemId!, "extra-slot"] },
            checkpoint with { InsertedItemIds = [""] },
            checkpoint with { InsertedItemIds = [null!] },
            checkpoint with { InsertedItemIds = [first.RemoteItemId!], Confirmation = first.RemoteItemId },
        }, invalid => Assert.Null(proof.Verify(WithCheckpoint(pending, invalid), after)));

        var confirmed = WithCheckpoint(pending, checkpoint with { InsertedItemIds = [first.RemoteItemId!], Rejected = true });
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [.. proof.Before.Tracks, second])));
        Assert.Null(proof.Verify(confirmed, WithTracks(after, [.. proof.Before.Tracks, first, OpaqueSlot("youtube", 4)])));
        Assert.Null(proof.Verify(confirmed, proof.Before));
        var original = Assert.IsType<PlaylistSyncBaseline>(proof.Verify(WithCheckpoint(pending, checkpoint with { Rejected = true }), proof.Before));
        Assert.Equal(proof.Baseline.Serialize(), original.Serialize());
    }

    [Fact]
    public void Verify_RejectsCapturedMembershipFromADifferentAccount()
    {
        var proof = new Proof("youtube");
        var captured = new PlaylistReadAccount(proof.Account, proof.Link.Service, proof.Account.ExpectedExternalAccountId!, 3);
        Assert.NotNull(proof.Verify(proof.Pending, proof.After with { CapturedAccount = captured }));
        Assert.Null(proof.Verify(proof.Pending, proof.After with { CapturedAccount = captured with { ExternalAccountId = "different" } }));
        Assert.Null(proof.Verify(proof.Pending, proof.After with { CapturedAccount = captured with { Service = "spotify" } }));
    }

    private static PlaylistSyncItem NewIntent(Proof proof, PlaylistRemoteTrack slot)
        => proof.Addition with
        {
            TrackId = Guid.NewGuid(), ExternalId = slot.ExternalId,
            DestinationBinding = proof.Addition.DestinationBinding! with { EntryId = Guid.NewGuid() }
        };

    private static (PlaylistRemoteTrack First, PlaylistRemoteTrack Second, PlaylistRemoteTrack Third) BatchSlots(Proof proof)
        => (proof.After.Tracks[^1], Slot("youtube", "added-second", 4), Slot("youtube", "added-third", 5));

    private static PlaylistSyncBaseline BatchIntent(Proof proof, params PlaylistRemoteTrack[] slots)
        => Reload(PlaylistAppendPlan.Prepare(proof.Link, proof.Account, proof.Before, LocalRevision,
            slots.Select(slot => NewIntent(proof, slot)).ToList()));

    private static PlaylistSyncBaseline WithCheckpoint(PlaylistSyncBaseline pending, PlaylistAppendCheckpoint append)
        => Reload(pending with { TrackWrite = pending.TrackWrite! with { Append = append } });
}
