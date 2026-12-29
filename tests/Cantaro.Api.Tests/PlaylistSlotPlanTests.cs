using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistSlotPlanTests
{
    [Theory]
    [InlineData(0, 3)]
    [InlineData(3, 0)]
    public void Arrange_RotatesWithOneMove(int from, int to)
    {
        int[] expected = from == 0 ? [1, 2, 3, 0] : [3, 0, 1, 2];
        var ranks = expected.Select((slot, rank) => (slot, rank)).ToDictionary(pair => pair.slot, pair => pair.rank);

        var plan = PlaylistSlotPlan.Arrange(4, ranks, [], allowMoves: true, limit: 1);

        Assert.Equal(new PlaylistSlotEdit(from, to), Assert.Single(plan.Edits));
        Assert.Equal(expected, plan.Order);
        Assert.False(plan.More);
        AssertReplay(4, plan, ranks.Keys, []);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void Arrange_ReordersAcrossPinnedGapsAndReportsTheAppliedPrefix(int limit)
    {
        var ranks = new Dictionary<int, int> { [7] = 0, [5] = 1, [2] = 2, [4] = 3, [0] = 4 };
        var removals = new List<int> { 1, 8 };

        var full = PlaylistSlotPlan.Arrange(10, ranks, removals, allowMoves: true, limit: 10);
        var prefix = PlaylistSlotPlan.Arrange(10, ranks, removals, allowMoves: true, limit: limit);

        Assert.Equal(new[] { 7, 5, 3, 2, 4, 6, 0, 9 }, full.Order);
        Assert.Equal(6, full.Edits.Count);
        Assert.Equal(new PlaylistSlotEdit[] { new(8, null), new(1, null) }, full.Edits.Take(2));
        Assert.False(full.More);
        AssertReplay(10, full, ranks.Keys, removals);

        Assert.Equal(full.Edits.Take(limit), prefix.Edits);
        Assert.Equal(limit < full.Edits.Count, prefix.More);
        AssertReplay(10, prefix, ranks.Keys, removals);
    }

    [Fact]
    public void Arrange_WithMovesDisabled_StillRemovesSlots()
    {
        var plan = PlaylistSlotPlan.Arrange(5, new() { [0] = 1, [3] = 0 }, [4, 1], allowMoves: false, limit: 2);

        Assert.Equal(new PlaylistSlotEdit[] { new(4, null), new(1, null) }, plan.Edits);
        Assert.Equal(new[] { 0, 2, 3 }, plan.Order);
        Assert.False(plan.More);
        AssertReplay(5, plan, [], [1, 4]);
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("foreign-external-account", false)]
    [InlineData("foreign-connected-account", false)]
    [InlineData("wrong-entry", false)]
    [InlineData("protected-entry", false)]
    public void Create_UsesOnlyEligibleEntryMembershipForMoves(string membership, bool canMoveGuardedSlot)
    {
        var link = Link("spotify");
        var guarded = Entry(link, 1, 2);
        var first = Entry(link, 2, 0);
        var last = Entry(link, 0, 1);
        var binding = PlaylistDestinationBinding.From(link, guarded);
        binding = membership switch
        {
            "foreign-external-account" => binding with { ExternalAccountId = "other-account" },
            "foreign-connected-account" => binding with { ConnectedServiceAccountId = link.ConnectedServiceAccountId + 1 },
            "wrong-entry" => binding with { EntryId = last.Id },
            _ => binding
        };
        PlaylistRemoteTrack[] slots = [Slot(0), Slot(1) with { DestinationBinding = binding }, Slot(2), Slot(3)];
        var removed = ToItem(link, slots[3]);
        HashSet<Guid> protectedEntries = membership == "protected-entry" ? [guarded.Id] : [];

        var plan = CreatePlan(link, slots, [guarded, first, last], previous: [removed], protectedEntries: protectedEntries);

        int[] expected = canMoveGuardedSlot ? [2, 0, 1] : [2, 1, 0];
        Assert.Equal(expected, plan.Order);
        Assert.Equal(new PlaylistSlotEdit(3, null), plan.Edits[0]);
        Assert.False(plan.More);
        AssertReplay(4, plan, canMoveGuardedSlot ? [0, 1, 2] : [0, 2], [3]);
    }

    [Theory]
    [InlineData("acknowledged", true)]
    [InlineData("legacy-acknowledged", true)]
    [InlineData("no-receipt", false)]
    [InlineData("duplicate-receipts", false)]
    [InlineData("different-recording", false)]
    [InlineData("different-youtube-item", false)]
    [InlineData("foreign-receipt", false)]
    [InlineData("protected-saved-entry", false)]
    [InlineData("protected-observed-entry", false)]
    [InlineData("retained-saved-entry", false)]
    [InlineData("retained-observed-entry", false)]
    public void Create_RemovesOnlyAcknowledgedOccurrencesOfDeletedEntries(string evidence, bool canRemove)
    {
        var link = Link("youtube");
        var savedEntry = Entry(link, 1, 1);
        var savedBinding = PlaylistDestinationBinding.From(link, savedEntry);
        PlaylistRemoteTrack[] slots = [Slot(0), Slot(1) with { DestinationBinding = savedBinding }, Slot(2)];
        var observed = slots.Select(slot => ToItem(link, slot)).ToArray();
        var receipt = observed[1];
        if (evidence is "legacy-acknowledged" or "protected-saved-entry" or "retained-saved-entry")
            observed[1] = observed[1] with { DestinationBinding = null };
        if (evidence is "legacy-acknowledged" or "protected-observed-entry" or "retained-observed-entry")
            receipt = receipt with { DestinationBinding = null };
        if (evidence == "different-recording")
            receipt = receipt with { TrackId = Id(999) };
        if (evidence == "different-youtube-item")
            receipt = receipt with { RemoteItemId = "recreated-occurrence" };
        if (evidence == "foreign-receipt")
            receipt = receipt with { DestinationBinding = savedBinding with { ExternalAccountId = "other-account" } };
        List<PlaylistSyncItem> previous = [observed[2]];
        if (evidence != "no-receipt")
            previous.Add(receipt);
        if (evidence == "duplicate-receipts")
            previous.Add(receipt);
        List<PlaylistEntry> local = [Entry(link, 0, 0)];
        if (evidence is "retained-saved-entry" or "retained-observed-entry")
            local.Add(Entry(link, 1, 1, track: 42));
        HashSet<Guid> protectedEntries = evidence is "protected-saved-entry" or "protected-observed-entry" ? [savedEntry.Id] : [];

        var plan = CreatePlan(link, slots, local, previous, observed, protectedEntries);

        Assert.Equal(canRemove ? new[] { 0 } : new[] { 0, 1 }, plan.Order);
        Assert.Equal(canRemove ? new PlaylistSlotEdit[] { new(2, null), new(1, null) } : [new(2, null)], plan.Edits);
        Assert.False(plan.More);
        AssertReplay(3, plan, [], canRemove ? [1, 2] : [2]);
    }

    [Theory]
    [InlineData("provider-id")]
    [InlineData("observed-id")]
    [InlineData("local-recording")]
    [InlineData("provider-alias")]
    public void Create_PinsAmbiguousOccurrencesWhileOrderingOtherSlots(string repeat)
    {
        var link = Link("spotify");
        PlaylistRemoteTrack[] slots = [Slot(0), Slot(1), Slot(2), Slot(3)];
        if (repeat == "provider-id")
            slots[3] = slots[3] with { ExternalId = slots[1].ExternalId, IsAvailable = false };
        if (repeat == "provider-alias")
            slots[3] = slots[3] with { TrackId = slots[1].TrackId };
        var local = new List<PlaylistEntry> { Entry(link, 2, 0), Entry(link, 0, 1), Entry(link, 1, 2) };
        if (repeat == "local-recording")
            local.Add(Entry(link, 4, 3, track: 1));
        var observed = slots.Select(slot => ToItem(link, slot)).ToList();
        var previous = new[] { observed[1] };
        if (repeat == "provider-id")
            observed.RemoveAt(3);
        if (repeat == "observed-id")
            observed.Add(observed[1]);

        var plan = CreatePlan(link, slots, local, previous, observed);

        Assert.Equal(new[] { 2, 1, 0, 3 }, plan.Order);
        AssertReplay(4, plan, [0, 2], []);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("held-slot")]
    [InlineData("held-observation")]
    [InlineData("deferred-slot")]
    [InlineData("unknown-recording")]
    public void Create_PinsUnavailableAndDisputedSlotsWhileEditingOtherSlots(string protection)
    {
        var link = Link("spotify");
        var guarded = Slot(1);
        var receipt = ToItem(link, guarded);
        var scope = new PlaylistReadScope(link.UserId, link.ConnectedServiceAccountId,
            link.ExternalAccountId, link.Service, link.ServicePlaylistId, null);
        var heldScope = scope with { Held = new(receipt, "held", null) };
        guarded = protection switch
        {
            "unavailable" => guarded with { IsAvailable = false },
            "held-slot" => guarded with { ReadScope = heldScope },
            "deferred-slot" => guarded with
            {
                ReadScope = scope with
                {
                    DeferredSpotify = new(receipt, null, Id(44), 1, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
                }
            },
            "unknown-recording" => guarded with { TrackId = null },
            _ => guarded
        };
        PlaylistRemoteTrack[] slots = [Slot(0), guarded, Slot(2), Slot(3)];
        var observed = slots.Select(slot => ToItem(link, slot)).ToArray();
        if (protection == "held-observation")
            observed[1] = observed[1] with { ReadScope = heldScope };
        if (protection is "held-slot" or "deferred-slot")
            observed[1] = receipt;
        if (protection == "unknown-recording")
            receipt = observed[1];

        var plan = CreatePlan(link, slots, [Entry(link, 2, 0), Entry(link, 0, 1)],
            previous: [receipt, observed[3]], observed: observed);

        Assert.Equal(new[] { 2, 1, 0 }, plan.Order);
        AssertReplay(4, plan, [0, 2], [3]);
    }

    [Fact]
    public void Create_PinsDeferredSpotifyReceiptsFromTheObservedRead()
    {
        var link = Link("spotify");
        var guarded = Entry(link, 1, 2);
        PlaylistRemoteTrack[] slots = [Slot(0), Slot(1) with { ObservationId = Id(45) }, Slot(2)];
        var observed = slots.Select(slot => ToItem(link, slot)).ToArray();
        var receipt = observed[1] with
        {
            DestinationBinding = PlaylistDestinationBinding.From(link, guarded)
        };
        observed[1] = receipt with
        {
            ReadScope = new(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId, link.Service,
                link.ServicePlaylistId, null)
            {
                DeferredSpotify = new(receipt, null, Id(44), 1, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
            }
        };

        var plan = CreatePlan(link, slots, [Entry(link, 2, 0), Entry(link, 0, 1), guarded],
            previous: [receipt], observed: observed);

        Assert.Equal(new[] { 2, 1, 0 }, plan.Order);
        AssertReplay(3, plan, [0, 2], []);
    }

    [Theory]
    [InlineData("exact", true, false)]
    [InlineData("reused-item-id", false, true)]
    [InlineData("lost-binding", false, true)]
    [InlineData("protected-sibling", false, true)]
    [InlineData("both-still-local", false, false)]
    [InlineData("already-removed", false, false)]
    public void RepeatedYouTubeRemovals_RequireCurrentProofOfTheDeletedOccurrence(string evidence,
        bool expectedRemoval, bool expectedDeferred)
    {
        var link = Link("youtube");
        var survivor = Entry(link, 0, 0);
        var deleted = Entry(link, 1, 1, track: 0);
        var first = Slot(0) with { DestinationBinding = PlaylistDestinationBinding.From(link, survivor) };
        var second = first with
        {
            Position = 1, RemoteItemId = Slot(1).RemoteItemId,
            DestinationBinding = PlaylistDestinationBinding.From(link, deleted)
        };
        var previous = new[] { first, second }.Select(slot => ToItem(link, slot)).ToArray();
        second = evidence switch
        {
            "reused-item-id" => second with { RemoteItemId = first.RemoteItemId },
            "lost-binding" => second with { DestinationBinding = null },
            "already-removed" => second with { RemoteItemId = Slot(2).RemoteItemId, DestinationBinding = null },
            _ => second
        };
        PlaylistRemoteTrack[] slots = [first, second];
        PlaylistEntry[] local = evidence == "both-still-local" ? [survivor, deleted] : [survivor];
        HashSet<Guid> protectedEntries = evidence == "protected-sibling" ? [survivor.Id] : [];

        var (removals, deferred) = PlaylistSlotPlan.FindRepeatedYouTubeRemovals(link,
            new(link.ServicePlaylistId, "Playlist", slots), previous, slots.Select(slot => ToItem(link, slot)).ToArray(),
            local, protectedEntries, canWrite: true);

        Assert.Equal(expectedRemoval ? [1] : [], removals);
        Assert.Equal(expectedDeferred, deferred);
    }

    [Theory]
    [InlineData("spotify", 100)]
    [InlineData("youtube", 25)]
    public void Create_StopsAtTheProviderEditLimit(string service, int limit)
    {
        var link = Link(service);
        var slots = Enumerable.Range(0, limit + 1).Select(slot => Slot(slot)).ToArray();
        var previous = slots.Select(slot => ToItem(link, slot)).ToArray();

        var plan = CreatePlan(link, slots, [], previous);

        Assert.True(plan.More);
        Assert.Equal(limit, plan.Edits.Count);
        Assert.Equal(new[] { 0 }, plan.Order);
        AssertReplay(slots.Length, plan, [], Enumerable.Range(1, limit).ToArray());
    }

    [Fact]
    public void Arrange_ReplaysDeterministicMixedPlans()
    {
        var random = new Random(5317);
        for (var sample = 0; sample < 128; sample++)
        {
            var count = random.Next(13);
            var survivors = new List<int>();
            var movable = new HashSet<int>();
            var removals = new List<int>();
            for (var slot = 0; slot < count; slot++)
            {
                var kind = random.Next(4);
                if (kind == 0)
                {
                    removals.Add(slot);
                    continue;
                }
                survivors.Add(slot);
                if (kind >= 2)
                    movable.Add(slot);
            }
            var localOrder = movable.Order().ToArray();
            random.Shuffle(localOrder);
            var ranks = localOrder.Select((slot, rank) => (slot, rank)).ToDictionary(pair => pair.slot, pair => pair.rank);
            var expected = survivors.ToArray();
            var rank = 0;
            for (var index = 0; index < expected.Length; index++)
                if (movable.Contains(expected[index]))
                    expected[index] = localOrder[rank++];

            var plan = PlaylistSlotPlan.Arrange(count, ranks, removals, allowMoves: true, limit: count);

            Assert.False(plan.More);
            Assert.Equal(expected, plan.Order);
            AssertReplay(count, plan, movable, removals);
        }
    }

    private static void AssertReplay(int count, PlaylistSlotPlan plan, IReadOnlyCollection<int> movable,
        IReadOnlyCollection<int> removable)
    {
        var order = Enumerable.Range(0, count).ToList();
        foreach (var edit in plan.Edits)
        {
            Assert.InRange(edit.Position, 0, order.Count - 1);
            var slot = order[edit.Position];
            order.RemoveAt(edit.Position);
            if (edit.MoveTo is { } destination)
            {
                Assert.Contains(slot, movable);
                Assert.InRange(destination, 0, order.Count);
                Assert.NotEqual(edit.Position, destination);
                order.Insert(destination, slot);
            }
            else
            {
                Assert.Contains(slot, removable);
            }
        }
        Assert.Equal(order, plan.Order);
    }

    private static PlaylistSlotPlan CreatePlan(ServicePlaylistMapping link, PlaylistRemoteTrack[] slots,
        IReadOnlyList<PlaylistEntry> local, IReadOnlyList<PlaylistSyncItem>? previous = null,
        IReadOnlyList<PlaylistSyncItem>? observed = null, HashSet<Guid>? protectedEntries = null)
        => PlaylistSlotPlan.Create(link, new(link.ServicePlaylistId, "Playlist", slots), previous ?? [],
            observed ?? slots.Select(slot => ToItem(link, slot)).ToArray(), local, protectedEntries ?? [], allowMoves: true);

    private static PlaylistSyncItem ToItem(ServicePlaylistMapping link, PlaylistRemoteTrack slot)
        => PlaylistSyncItem.From(slot, link.Service) with { RemoteItemId = slot.RemoteItemId };

    private static PlaylistRemoteTrack Slot(int slot)
        => new($"recording-{slot}", Id(100 + slot), null, $"Track {slot}", slot, RemoteItemId: $"occurrence-{slot}");

    private static PlaylistEntry Entry(ServicePlaylistMapping link, int slot, int position, int? track = null)
        => new()
        {
            Id = Id(200 + slot), TrackId = Id(100 + (track ?? slot)), PlaylistId = link.PlaylistId,
            OwnerUserId = link.UserId, Position = position
        };

    private static ServicePlaylistMapping Link(string service) => new()
    {
        Id = Id(1), PlaylistId = Id(2), UserId = 3, ConnectedServiceAccountId = 4,
        ExternalAccountId = "account", Service = service, ServicePlaylistId = "playlist", SyncMode = "from_cantaro"
    };

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
