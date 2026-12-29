using System.Diagnostics;
using Cantaro.Api.Configuration;
using Cantaro.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileAsync_AdditionsRequireFullPreflightAlongsideMovesAndDeletes(bool addsVideo)
    {
        await using var db = CreateOpaqueMembershipDb();
        var tail = Enumerable.Repeat("tail", 97).ToArray();
        var wire = new EditWire(["a", "b", "a", "c", .. tail]);
        var service = await CreateWireServiceAsync(db, wire);
        var writer = new YouTubePlaylistWriter(service);
        IPlaylistSnapshotSource provider = new YouTubePlaylistSyncProvider(db, service,
            new TrackMatchQueue(db, TimeProvider.System), new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance),
            new PlaylistCanonicalReconciliationService(db), Options.Create(new TrackMatchingOptions()));
        var capturedAt = Stopwatch.GetTimestamp();
        var capture = await provider.CaptureAsync(Account, "owned", default);
        var expected = capture.Membership with { CapturedAccount = capture.Account, CapturedTimestamp = capturedAt };
        Assert.Equal(3, wire.Calls.Count(call => call == "items"));
        wire.Calls.Clear();
        wire.Videos.Clear();
        string[] desired = addsVideo ? ["c", "a", "b", "new", .. tail] : ["c", "a", "b", .. tail];

        await writer.ReconcileAsync(Account, "owned", desired, expected, default);

        if (addsVideo)
        {
            Assert.Equal(["metadata", "items", "items", "items", "videos", "metadata", "delete", "move", "insert"], wire.Calls);
            Assert.Empty(wire.Targets);
            Assert.Equal(["a", "b", "c", "tail"], wire.Videos);
            Assert.Equal([("new", 3)], wire.Inserts);
        }
        else
        {
            Assert.Equal(["targets", "videos", "metadata", "delete", "move"], wire.Calls);
            Assert.Equal(["item-2", "item-3"], wire.Targets);
            Assert.Equal(["a", "c"], wire.Videos);
            Assert.Empty(wire.Inserts);
        }
        Assert.Equal("item-2", wire.Deleted);
        Assert.Equal([("item-3", 0)], wire.Moves);
        var verified = await provider.CaptureAsync(Account, "owned", default);
        Assert.Equal(desired, verified.Membership.Tracks.Select(track => track.ExternalId));
        Assert.Equal(addsVideo ? ["item-3", "item-0", "item-1", "inserted-0"] : ["item-3", "item-0", "item-1", "item-4"],
            verified.Membership.Tracks.Take(4).Select(track => track.RemoteItemId));
    }

    [Theory]
    [InlineData("replaced-id", "remote_changed")]
    [InlineData("position", "remote_changed")]
    [InlineData("different-video", "remote_changed")]
    [InlineData("other-playlist", "remote_changed")]
    [InlineData("video-private", "remote_changed")]
    [InlineData("revision", "remote_changed")]
    [InlineData("count", "remote_changed")]
    [InlineData("owner", "destination_unavailable")]
    public async Task ReconcileAsync_RejectsDriftBeforeMutating(string drift, string code)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a", "c"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        if (drift == "replaced-id") wire.ReplaceItemId(3, "replacement");
        else wire.Drift = drift;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.ReconcileAsync(Account, "owned", ["c", "a", "b"], expected, default));

        Assert.Equal(code, failure.Code);
        Assert.Equal(["item-2", "item-3"], wire.Targets);
        Assert.All(wire.Calls, call => Assert.Contains(call, new[] { "targets", "videos", "metadata" }));
    }

    [Fact]
    public async Task ReconcileAsync_RejectsCaptureFromOldCredentialsBeforeRequests()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture() with { CapturedAccount = new(Account, "youtube", "channel", 0) };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.ReconcileAsync(Account, "owned", ["b"], expected, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Empty(wire.Calls);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("owner", "destination_unavailable")]
    [InlineData("count", "remote_changed")]
    public async Task ReconcileAsync_RecentAppendChecksMembershipAndOwnedMetadata(string? drift, string? code)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        wire.Drift = drift;

        var write = () => writer.ReconcileAsync(Account, "owned", ["a", "b", "a", "new"], expected, default);

        if (code is null)
        {
            await write();
            Assert.Equal(["metadata", "items", "videos", "metadata", "insert"], wire.Calls);
            Assert.Equal([("new", 3)], wire.Inserts);
        }
        else
        {
            Assert.Equal(code, (await Assert.ThrowsAsync<PlatformApiException>(write)).Code);
            Assert.Equal(["metadata"], wire.Calls);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ReconcileAsync_RejectsAnAdditionAlreadyInsertedWithoutMetadataChange(bool withMoveAndDelete, bool duplicate)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(withMoveAndDelete ? ["a", "b", "c", "c"] : ["a", "b"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        var addition = duplicate ? "a" : "new";
        wire.ReplaceSlotWithoutMetadataChange(1, addition);
        string[] desired = withMoveAndDelete ? ["c", "a", "b", addition] : ["a", "b", addition];

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.ReconcileAsync(Account, "owned", desired, expected, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Empty(wire.Inserts);
        Assert.Empty(wire.Moves);
        Assert.Null(wire.Deleted);
    }

    [Theory]
    [InlineData("stale", "item-2")]
    [InlineData("legacy-account", "item-2")]
    [InlineData("legacy-item", "item-2")]
    [InlineData("comma-in-id", "item,2")]
    [InlineData("protected", "item-0")]
    public async Task ReconcileAsync_UsesFullPreflightForIneligibleCaptures(string kind, string deleted)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a"]) { UnavailableVideo = kind == "protected" ? "b" : null };
        if (kind == "comma-in-id") wire.ReplaceItemId(2, deleted);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        expected = kind switch
        {
            "stale" => expected with { CapturedTimestamp = Stopwatch.GetTimestamp() - Stopwatch.Frequency * 60 },
            "legacy-account" => expected with { CapturedAccount = null },
            "legacy-item" => expected with { Tracks = [.. expected.Tracks.Take(2), expected.Tracks[2] with { RemoteItemId = null }] },
            _ => expected
        };

        await writer.ReconcileAsync(Account, "owned", ["a", "b"], expected, default);

        Assert.Equal(["metadata", "items", "videos", "metadata", "delete"], wire.Calls);
        Assert.Equal(deleted, wire.Deleted);
        Assert.Equal(["a", "b"], wire.Videos);
    }

    [Fact]
    public async Task ReconcileAsync_UsesFullPreflightForAnExplicitSurvivor()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a"]);
        var writer = await CreateWireWriterAsync(db, wire);

        await writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["b", "a"], wire.Capture(),
            new Dictionary<string, string> { ["item-2"] = "a" }, default);

        Assert.Equal(["metadata", "items", "videos", "metadata", "delete"], wire.Calls);
        Assert.Equal("item-0", wire.Deleted);
    }

    [Fact]
    public async Task ReconcileAsync_UsesFullPreflightForMoreThanOnePageOfTargets()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(Enumerable.Repeat("a", 51).ToArray());
        var writer = await CreateWireWriterAsync(db, wire);

        await writer.ReconcileAsync(Account, "owned", [], wire.Capture(), default);

        Assert.Equal(["metadata", "items", "items", "videos", "metadata"], wire.Calls.Take(5));
        Assert.Equal(51, wire.Calls.Skip(5).Count(call => call == "delete"));
        Assert.Empty(wire.Targets);
    }

    [Fact]
    public async Task ReconcileAsync_UsesFullPreflightForAnInsertBeforeAnExistingOccurrence()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b"]);
        var writer = await CreateWireWriterAsync(db, wire);

        await writer.ReconcileAsync(Account, "owned", ["a", "new", "b"], wire.Capture(), default);

        Assert.Equal(["metadata", "items", "videos", "metadata", "insert"], wire.Calls);
        Assert.Equal([("new", 1)], wire.Inserts);
    }
}
