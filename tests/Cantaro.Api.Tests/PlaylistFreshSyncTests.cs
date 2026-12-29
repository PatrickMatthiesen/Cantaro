using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;

namespace Cantaro.Api.Tests;

public sealed class PlaylistFreshSyncTests(ITestOutputHelper output) : PlaylistUnmatchedReviewTestBase
{
    private const int UserId = 42;
    private const string RemoteId = "remote-playlist";
    private const string OriginalRevision = "original";
    private const string AppendedRevision = "appended";
    private const string AddedId = "verified-addition";

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task Import_PublishesAllSourceSlotsWhenTheLinkBecomesActive(string service)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        Assert.False(await scenario.Db.Playlists.AnyAsync());
        Assert.False(await scenario.Db.Tracks.AnyAsync());

        var source = scenario.Provider;
        source.SetSlots("first", null, "second", "first");
        var original = source.Remote;
        var playlistId = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);

        await using var inspection = scenario.NewContext();
        var playlist = await inspection.Playlists.AsNoTracking().SingleAsync();
        Assert.Equal(playlistId, playlist.Id);
        Assert.Equal(original.Name, playlist.Name);
        Assert.Equal(service, playlist.ImportedFromService);
        await AssertSourceAsync(inspection, playlistId, original);
        Assert.Equal(new[] { "first", "second" }, await ReadSourcesAsync(inspection));
        Assert.NotEmpty(source.Materializations);
        await AssertRepeatPreservesAsync(scenario, inspection, playlistId, original);
        var ids = (await ReadEntryState(inspection).ToArrayAsync()).Select(item => item.Id).ToArray();
        var slots = await inspection.PlaylistSourceOccurrences.AsNoTracking().OrderBy(item => item.Position)
            .Select(item => item.EntryId).ToArrayAsync();
        Assert.Equal(new Guid?[] { null, null, ids[1], null }, slots);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task RemoteAdditions_AssociateNewEntriesAfterImportAndKeepThemThroughTheNextRead(string service)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first");
        var id = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);
        await using var inspection = scenario.NewContext();
        await inspection.ServicePlaylistMappings.ExecuteUpdateAsync(set => set.SetProperty(row => row.SyncMode, "import_only"));
        source.SetSlots("first", "second");
        var original = Assert.Single(await ReadEntryState(inspection).ToArrayAsync());
        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.SyncAsync(id);
            var actual = await ReadEntryState(inspection).ToArrayAsync();
            Assert.Equal(2, actual.Length);
            Assert.Equal(original, actual[0]);
            var slots = await inspection.PlaylistSourceOccurrences.AsNoTracking().OrderBy(item => item.Position)
                .Select(item => item.EntryId).ToArrayAsync();
            Assert.Equal(actual.Select(item => (Guid?)item.Id), slots);
            Assert.Empty(source.OtherWrites);
            Assert.Empty(source.Appends);
        }
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("youtube", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", true)]
    public async Task ApprovedRename_DoesNotWaitForRecordingDecisionsOrOverwriteNewerNames(
        string service, bool changedRemotely)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", "second", "first");
        var before = source.Remote;
        var playlistId = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);
        await using var db = scenario.NewContext();
        await db.ServicePlaylistMappings.ExecuteUpdateAsync(set => set.SetProperty(row => row.DesiredName, "Approved"));
        if (changedRemotely) source.ChangeName("Newer name");
        await scenario.SyncAsync(playlistId);
        var active = await AssertSourceAsync(db, playlistId, source.Remote);
        Assert.Equal("partial", active.LastSyncStatus);
        Assert.Null(active.DesiredName);
        Assert.Equal(changedRemotely ? "Newer name" : null, active.PendingName);
        Assert.Equal(changedRemotely ? before.Name : "Approved", active.BaselineName);
        Assert.Equal(changedRemotely ? "Newer name" : "Approved", source.Remote.Name);
        Assert.Equal(before.Tracks.Select(SlotIdentity), source.Remote.Tracks.Select(SlotIdentity));
        Assert.Equal(source.Remote.Revision, PlaylistSyncBaseline.Parse(active.BaselineJson)!.ProviderRevision);
        await AssertRepeatPreservesAsync(scenario, db, playlistId, source.Remote);
        Assert.Equal(changedRemotely ? 0 : 1, source.Renames);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task NewRepeatOnThePlatformSurvivesAnEarlierSyncWithNoRepeats(string service)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", "second");
        var id = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);
        await using var db = scenario.NewContext();
        await AssertRepeatPreservesAsync(scenario, db, id, source.Remote);

        source.SetSlotsAtRevision("repeated", "first", "second", "first");
        await AssertRepeatPreservesAsync(scenario, db, id, source.Remote);
        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(PlaylistSyncIssue.RepeatedItems, link.LastSyncIssueCode);
        Assert.True((await PlaylistReceiptStore.ReadAsync(db, link, default))!.PreserveRepeatedItems);
        await AssertRepeatPreservesAsync(scenario, db, id, source.Remote);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task UseCantaroOnlyAuthorizesTheRepeatsInTheReviewedCopy(string service)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", "first");
        var playlist = scenario.AddPlaylist();
        var link = scenario.AddLink(playlist, "paused");
        link.InitialMode = "cantaro";
        scenario.AddEntry(playlist, 0, AddSource(scenario.Db, service, "first"));
        await scenario.Db.SaveChangesAsync();
        await scenario.Coordinator(scenario.Db).InitializeLinkAsync(UserId, playlist.Id, link.Id, "cantaro", default);

        await using var db = scenario.NewContext();
        await scenario.Coordinator(db).RunAsync(UserId, playlist.Id, service, default, readOnly: true);
        var reviewed = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db,
            await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(), default));
        Assert.True(reviewed.ReplaceReviewedRepeats);
        Assert.False(reviewed.PreserveRepeatedItems);

        // Even a new occurrence with unchanged playlist metadata needs protection.
        source.SetSlots("first", "first", "first");
        await AssertRepeatPreservesAsync(scenario, db, playlist.Id, source.Remote);
        var updated = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db,
            await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(), default));
        Assert.False(updated.ReplaceReviewedRepeats);
        Assert.True(updated.PreserveRepeatedItems);
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("youtube", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", true)]
    public async Task RepeatedSourceSlots_AreKeptOnUpgradeAndImportedOnceWhenDuplicatesAreEnabled(
        string service, bool legacy)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", "second", "first");
        var original = source.Remote;
        var id = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);
        await using var inspection = scenario.NewContext();
        if (legacy)
        {
            var current = await inspection.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            var old = (await PlaylistReceiptStore.ReadAsync(inspection, current, default))! with { PreserveRepeatedItems = null };
            await inspection.ServicePlaylistMappings.ExecuteUpdateAsync(set =>
                set.SetProperty(link => link.BaselineJson, old.Serialize()));
        }
        await AssertRepeatPreservesAsync(scenario, inspection, id, original);
        var firstIds = (await ReadEntryState(inspection).ToListAsync()).Select(entry => entry.Id).ToArray();
        Assert.Equal(2, firstIds.Length);
        await inspection.Playlists.ExecuteUpdateAsync(set => set.SetProperty(playlist => playlist.AllowDuplicateTracks, true));
        await scenario.SyncAsync(id);
        Assert.Equal(new[] { "first", "second", "first" }, await ReadSourcesAsync(inspection));
        Assert.Equal(firstIds, (await ReadEntryState(inspection).ToListAsync()).Take(2).Select(entry => entry.Id));
        await AssertRepeatPreservesAsync(scenario, inspection, id, original);
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("youtube", true)]
    public async Task RemoteRenameChecksTheCurrentProviderNameWithoutMatchingSongs(string service, bool changedAgain)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", null, "second");
        var playlistId = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, service, RemoteId, default);
        await using var db = scenario.NewContext();
        var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [source], scenario.Coordinator(db),
            new EphemeralDataProtectionProvider());
        var link = await db.ServicePlaylistMappings.SingleAsync();
        source.ChangeName("Provider name");
        link.PendingName = source.Remote.Name;
        await db.SaveChangesAsync();
        var matches = source.Materializations.Count;
        var proposal = await lifecycle.PreviewRenameProposalAsync(UserId, playlistId, link.Id, default);
        Assert.Equal("Provider name", proposal.PendingName);
        if (changedAgain)
        {
            source.ChangeName("Updated name");
            await Assert.ThrowsAsync<PlatformApiException>(() => lifecycle.DecideRenameProposalAsync(UserId, playlistId,
                link.Id, true, proposal.PreviewToken, default));
            Assert.Equal(proposal.CurrentName, await db.Playlists.Select(playlist => playlist.Name).SingleAsync());
        }
        else
        {
            await lifecycle.DecideRenameProposalAsync(UserId, playlistId, link.Id, true, proposal.PreviewToken, default);
            Assert.Equal(proposal.PendingName, await db.Playlists.Select(playlist => playlist.Name).SingleAsync());
        }
        Assert.Equal(matches, source.Materializations.Count);
        Assert.Equal(0, source.LegacyReads);
        Assert.Empty(source.Appends);
        Assert.Empty(source.OtherWrites);
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("order_conflict")]
    public async Task RenameRefresh_PreservesReasonWhySpotifyOrderIsBlocked(string status)
    {
        await using var scenario = await Scenario.CreateAsync("spotify", output);
        var source = scenario.Provider;
        source.SetSlots("first", null, "second");
        var id = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, "spotify", RemoteId, default);
        await using var db = scenario.NewContext();
        await db.ServicePlaylistMappings.ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSyncStatus, status));
        await scenario.Coordinator(db).RunAsync(source.Account.Context.UserId, id, null, default, readOnly: true);
        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal((status, PlaylistSyncIssue.UnavailableItems), (link.LastSyncStatus, link.LastSyncIssueCode));
        Assert.Empty(source.OtherWrites);
        Assert.Empty(source.Appends);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SpotifyOpaqueRepeat_KeepsReceiptUnlessAReadableSnapshotShowsRemoval(bool repeatReturns)
    {
        await using var scenario = await Scenario.CreateAsync("spotify", output);
        var source = scenario.Provider;
        source.SetSlots("first", "second", "first");
        var id = await scenario.Coordinator(scenario.Db).ImportAsync(source.Account.Context, "spotify", RemoteId, default);
        await using var inspection = scenario.NewContext();
        var original = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(
            inspection, await AssertSourceAsync(inspection, id, source.Remote), default));
        Assert.Equal(new[] { "first", "second", "first" }, original.Items.Select(item => item.ExternalId));
        Assert.True(original.PreserveRepeatedItems);
        Assert.False(await inspection.Playlists.Select(playlist => playlist.AllowDuplicateTracks).SingleAsync());
        Assert.Equal(new[] { "first", "second" }, await ReadSourcesAsync(inspection));
        var entries = await ReadEntryState(inspection).ToArrayAsync();

        source.SetSlotsAtRevision("opaque", "first", "second", null);
        await AssertSyncAsync(source.Remote, original.Items, preserveRepeatedItems: true);

        string[] readable = repeatReturns ? ["first", "second", "first"] : ["first", "second"];
        source.SetSlotsAtRevision("readable", readable);
        var complete = source.Remote;
        var expected = original.Items.Take(readable.Length).ToArray();
        await AssertSyncAsync(complete, expected, repeatReturns);
        await AssertSyncAsync(complete, expected, repeatReturns);

        async Task AssertSyncAsync(PlaylistRemoteSnapshot snapshot, IReadOnlyList<PlaylistSyncItem> receipts,
            bool preserveRepeatedItems)
        {
            await scenario.SyncAsync(id);

            var link = await AssertSourceAsync(inspection, id, snapshot);
            var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(inspection, link, default));
            Assert.Equal(snapshot.Revision, baseline.ProviderRevision);
            Assert.Equal(preserveRepeatedItems, baseline.PreserveRepeatedItems);
            Assert.Equal(ReceiptMembership(receipts), ReceiptMembership(baseline.Items));
            Assert.Null(link.LastError);
            Assert.Null(link.PendingWriteJson);
            Assert.Equal(entries, await ReadEntryState(inspection).ToArrayAsync());
            Assert.Empty(source.Appends);
            Assert.Empty(source.OtherWrites);
            Assert.Equal(0, source.Renames);
        }

        static IEnumerable<(string? ExternalId, Guid? TrackId, Guid? ObservationId, string? Service)> ReceiptMembership(
            IEnumerable<PlaylistSyncItem> items)
            => items.Select(item => (item.ExternalId, item.TrackId, item.ObservationId, item.Service));
    }

    [Theory]
    [InlineData("spotify", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", false)]
    [InlineData("youtube", true)]
    public async Task InitializeCombine_KeepsLocalEntriesAndPublishesOriginalSlots(string service, bool allowDuplicates)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", null, "second", "first");
        var original = source.Remote;
        var playlist = scenario.AddPlaylist(allowDuplicates);
        var link = scenario.AddLink(playlist, "paused");
        link.InitialMode = "combine";
        var localOnly = scenario.AddEntry(playlist, 0);
        var shared = scenario.AddEntry(playlist, 1, AddSource(scenario.Db, service, "first"));
        await scenario.Db.SaveChangesAsync();

        await scenario.Coordinator(scenario.Db).InitializeLinkAsync(UserId, playlist.Id, link.Id, "combine", default);

        await using var inspection = scenario.NewContext();
        var active = await AssertSourceAsync(inspection, playlist.Id, original);
        Assert.Equal(link.Id, active.Id);
        Assert.Null(active.InitialMode);
        var entries = await ReadEntryState(inspection).ToArrayAsync();
        Assert.Equal(localOnly.Id, entries[0].Id);
        Assert.Equal((shared.Id, shared.TrackObservationId), (entries[1].Id, entries[1].ObservationId));
        Assert.Equal(allowDuplicates ? [null, "first", "second", "first"] : [null, "first", "second"],
            await ReadSourcesAsync(inspection));
        Assert.NotEmpty(source.Materializations);
        await AssertRepeatPreservesAsync(scenario, inspection, playlist.Id, original);
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task Sync_UsesFreshCaptureToAppendOneVerifiedSongAndDoesNotReplayIt(string service)
    {
        await using var scenario = await Scenario.CreateAsync(service, output);
        var source = scenario.Provider;
        source.SetSlots("first", "second");
        var original = source.Remote;
        var playlist = scenario.AddPlaylist();
        var link = scenario.AddLink(playlist, "active");
        var originalEntries = original.Tracks.Select(slot => scenario.AddEntry(playlist, slot.Position,
            AddSource(scenario.Db, service, slot.ExternalId))).ToArray();
        var added = scenario.AddEntry(playlist, originalEntries.Length);
        var verification = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = service, ExternalId = AddedId, TrackId = added.TrackId, FactsJson = "{}"
        };
        CatalogFixture.Verify(verification, new ProviderCatalogFacts
        {
            Title = "Independent song", Artist = "Test artist", DurationSeconds = 160
        });
        scenario.Db.ProviderCatalogItems.Add(verification);
        foreach (var (slot, entry) in original.Tracks.Zip(originalEntries))
            source.Bind(slot.ExternalId, link, entry);
        source.Bind(AddedId, link, added);
        link.BaselineName = playlist.Name;
        link.BaselineJson = new PlaylistSyncBaseline(original.Tracks.Zip(originalEntries, (slot, entry) =>
            new PlaylistSyncItem(entry.TrackId, entry.TrackObservationId, slot.ExternalId, service,
                PlaylistDestinationBinding.From(link, entry)) { RemoteItemId = slot.RemoteItemId }).ToList(),
            original.Revision).Serialize();
        await scenario.Db.SaveChangesAsync();
        var localEntries = await ReadEntryState(scenario.Db).ToArrayAsync();

        await scenario.SyncAsync(playlist.Id);

        Assert.Empty(source.OtherWrites);
        var append = Assert.Single(source.Appends);
        Assert.Equal(new[] { AddedId }, append.Additions);
        Assert.Equal(OriginalRevision, append.Expected.Revision);
        Assert.Equal(original.Tracks.Select(SlotIdentity), append.Expected.Tracks.Select(SlotIdentity));
        Assert.Contains((OriginalRevision, link.Id), source.Materializations);
        Assert.Contains(AppendedRevision, source.Captures);
        Assert.Equal(0, source.LegacyReads);
        Assert.Empty(source.Resolutions);
        Assert.Equal(original.Tracks.Select(SlotIdentity), source.Remote.Tracks.Take(original.Tracks.Count).Select(SlotIdentity));
        var suffix = Assert.Single(source.Remote.Tracks.Skip(original.Tracks.Count));
        Assert.Equal((original.Tracks.Count, AddedId, true), (suffix.Position, suffix.ExternalId, suffix.IsAvailable));

        await using var inspection = scenario.NewContext();
        var saved = await AssertSourceAsync(inspection, playlist.Id, source.Remote);
        Assert.Null(saved.LastError);
        Assert.Null(saved.PendingWriteJson);
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(inspection, saved, default));
        Assert.Equal(AppendedRevision, baseline.ProviderRevision);
        Assert.Equal(new[] { "first", "second", AddedId }, baseline.Items.Select(item => item.ExternalId));
        Assert.Equal(added.Id, baseline.Items[^1].DestinationBinding?.EntryId);
        Assert.Equal(localEntries, await ReadEntryState(inspection).ToArrayAsync());

        await AssertRepeatPreservesAsync(scenario, inspection, playlist.Id, source.Remote, expectedAppends: 1);
        Assert.Empty(source.Resolutions);
    }

    private static async Task AssertRepeatPreservesAsync(Scenario scenario, ApplicationDbContext inspection, Guid playlistId,
        PlaylistRemoteSnapshot expected, int expectedAppends = 0)
    {
        var source = scenario.Provider;
        Assert.Equal(expectedAppends, source.Appends.Count);
        Assert.Empty(source.OtherWrites);
        Assert.Equal(0, source.LegacyReads);
        var entries = await ReadEntryState(inspection).ToArrayAsync();
        var revision = await inspection.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync();
        var captures = source.Captures.Count;
        var materializations = source.Materializations.Count;

        await scenario.SyncAsync(playlistId);

        Assert.Contains(expected.Revision!, source.Captures.Skip(captures));
        Assert.Equal(expectedAppends, source.Appends.Count);
        Assert.Empty(source.OtherWrites);
        Assert.Equal(0, source.LegacyReads);
        Assert.Equal(expected.Tracks.Select(SlotIdentity), source.Remote.Tracks.Select(SlotIdentity));
        var link = await AssertSourceAsync(inspection, playlistId, expected);
        Assert.Contains((expected.Revision!, link.Id), source.Materializations.Skip(materializations));
        Assert.True(link.LastSyncStatus != "error", link.LastError);
        Assert.Null(link.PendingWriteJson);
        Assert.Equal(entries, await ReadEntryState(inspection).ToArrayAsync());
        Assert.Equal(revision, await inspection.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync());
    }

    private static async Task<ServicePlaylistMapping> AssertSourceAsync(ApplicationDbContext db, Guid playlistId,
        PlaylistRemoteSnapshot expected)
    {
        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal((playlistId, "active", RemoteId), (link.PlaylistId, link.State, link.ServicePlaylistId));
        var slots = await ReadSourceOccurrencesAsync(db, link, expected.Revision!, expected.Tracks.Count);
        Assert.Equal(expected.Tracks.Select(SlotIdentity),
            slots.Select(slot => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId)));
        return link;
    }

    private static (int Position, string? ExternalId, bool IsAvailable, string? RemoteItemId) SlotIdentity(PlaylistRemoteTrack slot)
        => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId);

    private static Task<string?[]> ReadSourcesAsync(ApplicationDbContext db)
        => db.PlaylistEntries.OrderBy(entry => entry.Position)
            .Select(entry => entry.TrackObservation == null ? null : entry.TrackObservation.ExternalId).ToArrayAsync();

    private static TrackObservation AddSource(ApplicationDbContext db, string service, string externalId)
    {
        var track = new Track { Id = Guid.NewGuid() };
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = service, ExternalId = externalId, Title = externalId,
            Track = track, TrackId = track.Id, InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Matched
        };
        db.TrackObservations.Add(observation);
        return observation;
    }

    private sealed class Scenario(SqliteConnection connection, DbContextOptions<ApplicationDbContext> options,
        ApplicationDbContext db, SourceProvider provider, ILogger<PlaylistSyncCoordinator> logger) : IAsyncDisposable
    {
        public ApplicationDbContext Db => db;
        public SourceProvider Provider => provider;

        public static async Task<Scenario> CreateAsync(string service, ITestOutputHelper output)
        {
            var connection = new SqliteConnection($"Data Source=fresh-sync-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Foreign Keys=True");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection.ConnectionString).Options;
            var db = new SqliteReviewDbContext(options);
            await db.Database.EnsureCreatedAsync();
            var account = new ConnectedServiceAccount
            {
                Id = 51, UserId = UserId, Service = service, ExternalAccountId = "owner", TokenVersion = 2
            };
            db.AddRange(TestUserFactory.Create(UserId, "playlist-fresh@example.test"), account);
            await db.SaveChangesAsync();
            return new(connection, options, db, new SourceProvider(new(
                new(UserId, account.Id, account.ExternalAccountId), service, account.ExternalAccountId, account.TokenVersion)),
                new TestLogger(output));
        }

        public ApplicationDbContext NewContext() => new SqliteReviewDbContext(options);

        public PlaylistSyncCoordinator Coordinator(ApplicationDbContext context)
        {
            provider.Db = context;
            return new(context, [provider], [provider], TimeProvider.System, logger);
        }

        public async Task SyncAsync(Guid playlistId)
        {
            await using var context = NewContext();
            await Coordinator(context).RunAsync(UserId, playlistId, provider.PlatformId, default);
        }

        public Playlist AddPlaylist(bool allowDuplicates = false)
        {
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = provider.Remote.Name,
                AllowDuplicateTracks = allowDuplicates };
            db.Playlists.Add(playlist);
            return playlist;
        }

        public ServicePlaylistMapping AddLink(Playlist playlist, string state)
        {
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), UserId = UserId, PlaylistId = playlist.Id,
                ConnectedServiceAccountId = provider.Account.Context.ConnectedServiceAccountId,
                ExternalAccountId = provider.Account.ExternalAccountId, Service = provider.PlatformId,
                ServicePlaylistId = RemoteId, State = state, SyncMode = "bidirectional"
            };
            db.ServicePlaylistMappings.Add(link);
            return link;
        }

        public PlaylistEntry AddEntry(Playlist playlist, int position, TrackObservation? observation = null)
        {
            var track = observation?.Track ?? new Track { Id = Guid.NewGuid() };
            var entry = new PlaylistEntry
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = UserId, Position = position,
                Track = track, TrackId = track.Id, TrackObservation = observation, TrackObservationId = observation?.Id
            };
            db.PlaylistEntries.Add(entry);
            return entry;
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class SourceProvider(PlaylistReadAccount account)
        : IPlaylistSyncProvider, IPlaylistAppendWriter, IPlaylistSnapshotSource
    {
        private readonly Dictionary<string, (PlaylistEntry Entry, PlaylistDestinationBinding Binding)> bindings = [];
        public PlaylistReadAccount Account => account;
        public ApplicationDbContext Db { get; set; } = null!;
        public string PlatformId => account.Service;
        public PlaylistRemoteSnapshot Remote { get; private set; } = null!;
        public List<string> Captures { get; } = [];
        public List<(string Revision, Guid? MappingId)> Materializations { get; } = [];
        public List<(string[] Additions, PlaylistRemoteSnapshot Expected)> Appends { get; } = [];
        public List<string> OtherWrites { get; } = [];
        public List<Guid> Resolutions { get; } = [];
        public int LegacyReads { get; private set; }
        public int Renames { get; private set; }

        public void ChangeName(string name) => Remote = Remote with { Name = name, Revision = "renamed" };

        private PlaylistRemoteTrack Slot(string? externalId, int position)
        {
            var itemId = PlatformId == "youtube" ? $"item-{position}" : null;
            return new(externalId ?? $"!unavailable:{itemId ?? position.ToString()}", null, null, externalId ?? "",
                position, externalId is not null, RemoteItemId: itemId);
        }

        public void SetSlots(params string?[] externalIds)
            => SetSlotsAtRevision(OriginalRevision, externalIds);

        public void SetSlotsAtRevision(string revision, params string?[] externalIds)
            => Remote = new(RemoteId, "Offline playlist", externalIds.Select(Slot).ToArray(), revision,
                UnavailableItemCount: externalIds.Count(id => id is null));

        public void Bind(string externalId, ServicePlaylistMapping link, PlaylistEntry entry)
            => bindings.Add(externalId, (entry, PlaylistDestinationBinding.From(link, entry)));

        public Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext requested, string id, CancellationToken ct)
        {
            Assert.Equal(account.Context, requested);
            Assert.Equal(RemoteId, id);
            var captured = Remote;
            Captures.Add(captured.Revision!);
            return Task.FromResult(new PlaylistCapturedRead(account, captured, (mappingId, token) =>
                MaterializeAsync(captured, mappingId, token)));
        }

        private Task<PlaylistRemoteSnapshot> MaterializeAsync(PlaylistRemoteSnapshot captured, Guid? mappingId, CancellationToken ct)
        {
            Materializations.Add((captured.Revision!, mappingId));
            return PlaylistReadIngestion.RunAsync(Db, account, async db =>
            {
                var sources = await db.TrackObservations.Where(observation => observation.SourceType == PlatformId)
                    .ToDictionaryAsync(observation => observation.ExternalId, ct);
                var slots = new List<PlaylistRemoteTrack>();
                foreach (var slot in captured.Tracks)
                {
                    if (!slot.IsAvailable)
                        slots.Add(slot);
                    else if (bindings.TryGetValue(slot.ExternalId, out var bound))
                        slots.Add(slot with
                        {
                            TrackId = bound.Entry.TrackId, ObservationId = bound.Entry.TrackObservationId,
                            DestinationBinding = bound.Binding
                        });
                    else
                    {
                        if (!sources.TryGetValue(slot.ExternalId, out var observation))
                        {
                            observation = AddSource(db, PlatformId, slot.ExternalId);
                            sources.Add(slot.ExternalId, observation);
                        }
                        slots.Add(slot with { TrackId = observation.TrackId, ObservationId = observation.Id });
                    }
                }
                return captured with { Tracks = slots };
            }, ct);
        }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext requested, string id, CancellationToken ct)
        {
            LegacyReads++;
            throw new InvalidOperationException("The coordinator must use the fresh capture.");
        }

        public async Task<string> AppendAsync(PlatformAccountContext requested, string id, IReadOnlyList<string> additions,
            PlaylistRemoteSnapshot expected, CancellationToken ct, Func<CancellationToken, Task>? beforeSend = null)
        {
            Assert.Equal(account.Context, requested);
            Assert.Equal(RemoteId, id);
            Assert.Equal(Remote.Revision, Captures.Last());
            if (beforeSend is not null) await beforeSend(ct);
            Appends.Add((additions.ToArray(), expected));
            var added = Slot(Assert.Single(additions), Remote.Tracks.Count);
            Remote = Remote with { Tracks = [.. Remote.Tracks, added], Revision = AppendedRevision };
            return added.RemoteItemId ?? AppendedRevision;
        }

        public Task<string?> ResolveAsync(PlatformAccountContext requested, PlaylistEntry entry, CancellationToken ct)
        {
            Resolutions.Add(entry.Id);
            return Task.FromResult<string?>(null);
        }

        public Task ReconcileAsync(PlatformAccountContext requested, string id, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct) => throw UnexpectedWrite(nameof(ReconcileAsync));
        public Task RenameAsync(PlatformAccountContext requested, string id, string name, CancellationToken ct)
            => throw UnexpectedWrite(nameof(RenameAsync));
        public Task RenameAsync(PlatformAccountContext requested, string id, string name, string expectedName, CancellationToken ct)
        {
            Assert.Equal(account.Context, requested);
            Assert.Equal(RemoteId, id);
            Assert.Equal(expectedName, Remote.Name);
            Renames++;
            ChangeName(name);
            return Task.CompletedTask;
        }
        public Task DeleteAsync(PlatformAccountContext requested, string id, CancellationToken ct)
            => throw UnexpectedWrite(nameof(DeleteAsync));
        public Task<string> CreatePlaylistAsync(PlatformAccountContext requested, string name, CancellationToken ct)
            => throw UnexpectedWrite(nameof(CreatePlaylistAsync));

        public Task ValidateDestinationAsync(PlatformAccountContext requested, string id, CancellationToken ct)
            => Task.CompletedTask;
        public Task ValidateCreationAsync(PlatformAccountContext requested, CancellationToken ct)
            => Task.CompletedTask;
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext requested, CancellationToken ct)
            => throw new NotSupportedException();

        private InvalidOperationException UnexpectedWrite(string operation)
        {
            OtherWrites.Add(operation);
            return new InvalidOperationException($"Unexpected remote mutation: {operation}");
        }
    }

    private sealed class TestLogger(ITestOutputHelper output) : ILogger<PlaylistSyncCoordinator>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) output.WriteLine($"{formatter(state, exception)}{Environment.NewLine}{exception}");
        }
    }
}
