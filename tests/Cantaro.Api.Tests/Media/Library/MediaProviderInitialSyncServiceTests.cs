using System.Data.Common;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MediaProviderInitialSyncServiceTests
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SyncAsync_StaleExistingAniListEntry_RecoversBeforePublishingProgress()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(includeExistingProvider: true);
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, includeExistingLink: true);
        entry.Status = MediaLibraryStatuses.Planned;
        entry.ProgressEpisodes = 0;
        var binding = await fixture.SeedExistingBindingAsync(entry);
        var remoteUpdate = fixture.Now.AddDays(1);
        binding.LastRemoteUpdateAt = remoteUpdate;
        await fixture.Db.SaveChangesAsync();
        fixture.Db.ChangeTracker.Clear();
        fixture.ExistingProvider!.Snapshot = SnapshotFor(
            InitialSyncFixture.ExistingProviderId,
            RemoteItem(providerMediaId: InitialSyncFixture.ExistingMediaId,
                status: MediaLibraryStatuses.Current, progressEpisodes: 18, remoteUpdatedAt: remoteUpdate));
        fixture.Provider.Snapshot = Snapshot();

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id, fixture.Provider.ProviderId, CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        var persisted = await fixture.Db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Planned, persisted.Status);
        Assert.Equal(0, persisted.ProgressEpisodes);

        var aniListPreview = await fixture.Service.PreviewAsync(
            fixture.User.Id, InitialSyncFixture.ExistingProviderId, CancellationToken.None);
        await fixture.Service.ApplyAsync(fixture.User.Id, InitialSyncFixture.ExistingProviderId,
            Assert.IsType<string>(aniListPreview.Fingerprint), CancellationToken.None);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        fixture.Db.ChangeTracker.Clear();

        var malPreview = await fixture.Service.PreviewAsync(
            fixture.User.Id, fixture.Provider.ProviderId, CancellationToken.None);
        await fixture.Service.ApplyAsync(fixture.User.Id, fixture.Provider.ProviderId,
            Assert.IsType<string>(malPreview.Fingerprint), CancellationToken.None);
        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(operation.PayloadJson, SerializerOptions);
        Assert.Equal(MediaLibraryStatuses.Current, request!.Status);
        Assert.Equal(18, request.ProgressEpisodes);
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("source-was-only-seen")]
    [InlineData("source-link-has-wrong-title")]
    [InlineData("source-changed-after-apply")]
    [InlineData("source-link-changed-after-apply")]
    [InlineData("source-account-replaced-after-apply")]
    [InlineData("source-reconnect-required-after-apply")]
    [InlineData("target-version-regressed")]
    public async Task ApplyAsync_ExportsImportedStateOnlyWithVerifiedSource(string scenario)
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(includeExistingProvider: true);
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, includeExistingLink: true);
        entry.LastLocalEditAt = null;
        entry.LastMutationSource = MediaMutationSources.ProviderImport;
        entry.ProgressEpisodes = 18;
        var source = await fixture.SeedExistingBindingAsync(entry);
        var sourceVersion = fixture.Now.AddHours(-1);
        var targetVersion = fixture.Now.AddHours(-2);
        source.LastRemoteUpdateAt = sourceVersion;
        const string otherMediaId = "154588";
        MediaProviderLink? otherLink = null;
        if (scenario is "source-link-has-wrong-title" or "source-link-changed-after-apply")
        {
            var otherEntry = await fixture.SeedEntryAsync(
                includeTargetLink: false, includeExistingLink: true, existingMediaId: otherMediaId);
            otherLink = otherEntry.MediaTitle!.ProviderLinks.Single();
            if (scenario == "source-link-has-wrong-title")
            {
                source.MediaProviderLinkId = otherLink.Id;
            }
        }
        if (scenario == "target-version-regressed")
        {
            var target = await fixture.SeedTargetBindingAsync(entry);
            target.LastRemoteUpdateAt = fixture.Now;
        }
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            progressEpisodes: 4, score: entry.Score, remoteUpdatedAt: targetVersion));
        fixture.ExistingProvider!.Snapshot = SnapshotFor(InitialSyncFixture.ExistingProviderId, RemoteItem(
            providerMediaId: scenario == "source-link-has-wrong-title" ? otherMediaId : InitialSyncFixture.ExistingMediaId,
            score: entry.Score, remoteUpdatedAt: sourceVersion,
            progressEpisodes: scenario == "source-was-only-seen" ? 20 : 18));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id, fixture.Provider.ProviderId, CancellationToken.None);
        var result = await fixture.Service.ApplyAsync(fixture.User.Id, fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint), CancellationToken.None);
        if (scenario is "source-was-only-seen" or "source-link-has-wrong-title" or "target-version-regressed")
        {
            Assert.Equal(0, preview.WillUpdate);
            Assert.Equal(0, result.QueuedOperations);
            return;
        }

        Assert.Equal(1, preview.WillUpdate);
        Assert.Equal(1, result.QueuedOperations);
        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        var sourceAccountId = fixture.ExistingAccount!.Id;
        switch (scenario)
        {
            case "source-changed-after-apply":
                source.LastRemoteUpdateAt = sourceVersion.AddMinutes(1);
                await fixture.Db.SaveChangesAsync();
                break;
            case "source-link-changed-after-apply":
                source.MediaProviderLinkId = otherLink!.Id;
                await fixture.Db.SaveChangesAsync();
                break;
            case "source-account-replaced-after-apply":
                await fixture.Db.ConnectedServiceAccounts.Where(account => account.Id == sourceAccountId)
                    .ExecuteUpdateAsync(update => update.SetProperty(account => account.ExternalAccountId, "replacement-viewer"));
                break;
            case "source-reconnect-required-after-apply":
                await fixture.Db.ConnectedServiceAccounts.Where(account => account.Id == sourceAccountId)
                    .ExecuteUpdateAsync(update => update.SetProperty(account => account.ConnectionState, "reconnect_required"));
                break;
        }
        var worker = new MediaProviderOperationProcessor(fixture.Db,
            new MediaProviderRegistry([fixture.Provider]), NullLogger<MediaProviderOperationProcessor>.Instance);
        var execution = await worker.ProcessOperationAsync(operation.Id, CancellationToken.None);
        if (scenario != "confirmed")
        {
            Assert.Equal(MediaProviderOperationExecutionOutcome.Failed, execution.Outcome);
            Assert.Contains("Create a new sync preview", execution.LastError);
            Assert.Null(fixture.Provider.LastWrite);
        }
        else
        {
            Assert.Equal(MediaProviderOperationExecutionOutcome.Succeeded, execution.Outcome);
            Assert.Equal(18, fixture.Provider.LastWrite!.ProgressEpisodes);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ApplyAsync_TargetNewerOverlap_ImportsInsteadOfOverwriting(bool hasLocalEdit, bool onlyFillsProgress)
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(includeExistingProvider: true);
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, includeExistingLink: true);
        await fixture.SeedExistingBindingAsync(entry);
        if (!hasLocalEdit)
        {
            entry.LastLocalEditAt = null;
        }
        if (onlyFillsProgress)
        {
            entry.Status = MediaLibraryStatuses.Completed;
            entry.Score = 90m;
            entry.ProgressEpisodes = null;
        }
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            status: MediaLibraryStatuses.Completed,
            score: 90m,
            progressEpisodes: 28,
            remoteUpdatedAt: fixture.Now.AddDays(1)));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.WillUpdate);
        Assert.Equal(onlyFillsProgress ? (int?)null : 4, entry.ProgressEpisodes);

        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id, fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint), CancellationToken.None);

        Assert.Equal(0, result.QueuedOperations);
        Assert.Equal(1, result.Updated);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        await fixture.Db.Entry(entry).ReloadAsync();
        Assert.Equal(MediaLibraryStatuses.Completed, entry.Status);
        Assert.Equal(90m, entry.Score);
        Assert.Equal(28, entry.ProgressEpisodes);
    }

    [Theory]
    [InlineData("older")]
    [InlineData("missing-version")]
    [InlineData("older-than-binding")]
    [InlineData("removed-remotely")]
    [InlineData("same-second")]
    public async Task ApplyAsync_LocalReset_RequiresKnownOlderTarget(string scenario)
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        entry.Status = MediaLibraryStatuses.Planned;
        entry.ProgressEpisodes = 0;
        entry.LastLocalEditAt = fixture.Now.AddMilliseconds(100);
        await fixture.Db.SaveChangesAsync();
        var remoteItem = RemoteItem(progressEpisodes: 18);
        if (scenario == "missing-version")
        {
            remoteItem.LastRemoteUpdateAt = null;
        }
        if (scenario == "same-second")
        {
            remoteItem.LastRemoteUpdateAt = fixture.Now;
        }
        if (scenario is "older-than-binding" or "removed-remotely")
        {
            var binding = await fixture.SeedTargetBindingAsync(entry);
            binding.LastRemoteUpdateAt = scenario == "removed-remotely" ? null : fixture.Now.AddMinutes(-15);
            binding.LastSyncedAt = fixture.Now;
            await fixture.Db.SaveChangesAsync();
        }
        fixture.Provider.Snapshot = scenario == "removed-remotely" ? Snapshot() : Snapshot(remoteItem);

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id, fixture.Provider.ProviderId, CancellationToken.None);
        var result = await fixture.Service.ApplyAsync(fixture.User.Id, fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint), CancellationToken.None);

        if (scenario != "older")
        {
            Assert.Equal(0, preview.WillAdd);
            Assert.Equal(0, result.Added);
            Assert.Equal(0, result.QueuedOperations);
            Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
            if (scenario == "older-than-binding")
            {
                var binding = await fixture.Db.MediaLibraryProviderBindings.AsNoTracking().SingleAsync();
                Assert.Equal(fixture.Now.AddMinutes(-15), binding.LastRemoteUpdateAt);
            }
            return;
        }

        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(operation.PayloadJson, SerializerOptions);
        Assert.True(request!.UpdateStatus);
        Assert.True(request.UpdateProgress);
        Assert.Equal(MediaLibraryStatuses.Planned, request.Status);
        Assert.Equal(0, request.ProgressEpisodes);
    }

    [Fact]
    public async Task ApplyAsync_KnownTargetLinkAbsentRemotely_CreatesBindingAndCompositeOperation()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot();

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.WillAdd);

        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);

        Assert.Equal(1, result.Added);
        Assert.Equal(1, result.QueuedOperations);
        var binding = await fixture.Db.MediaLibraryProviderBindings
            .Include(candidate => candidate.MediaProviderLink)
            .SingleAsync();
        Assert.Equal(entry.Id, binding.MediaLibraryEntryId);
        Assert.Equal(fixture.Provider.ProviderId, binding.MediaProviderLink!.Provider);
        Assert.Equal(InitialSyncFixture.TargetMediaId, binding.MediaProviderLink.ExternalId);
        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        Assert.Equal(MediaProviderOperationTypes.SyncLibraryState, operation.OperationType);
    }

    [Fact]
    public async Task ApplyAsync_HeldSimklLinkDoesNotSyncWithOrWithoutRemoteItem()
    {
        const string heldId = "anime:1883416";
        await using var fixture = await InitialSyncFixture.CreateAsync(targetProviderId: "simkl");
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, targetMediaId: heldId);
        var binding = await fixture.SeedTargetBindingAsync(entry);
        var remote = RemoteItem(heldId, status: MediaLibraryStatuses.Completed, score: 20, progressEpisodes: 0,
            remoteUpdatedAt: fixture.Now.AddHours(1), hasNonContiguousProgress: true);
        remote.WatchedEpisodes = [new() { SeasonNumber = 1, EpisodeNumber = 2 }];
        // Also include a held item with no catalog link.
        fixture.Provider.Snapshot = SnapshotFor("simkl", remote, RemoteItem("anime:1771537"));

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, "simkl", default);
        Assert.Equal(0, preview.WillAdd);
        Assert.Equal(0, preview.WillUpdate);
        Assert.Equal(0, preview.AlreadyAligned);
        Assert.Equal(0, preview.ProviderOnly);
        var applied = await fixture.Service.ApplyAsync(fixture.User.Id, "simkl", preview.Fingerprint!, default);
        Assert.Equal(0, applied.QueuedOperations);

        fixture.Provider.Snapshot = SnapshotFor("simkl");
        var absent = await fixture.Service.PreviewAsync(fixture.User.Id, "simkl", default);
        Assert.Equal(0, absent.WillAdd);
        applied = await fixture.Service.ApplyAsync(fixture.User.Id, "simkl", absent.Fingerprint!, default);
        Assert.Equal(0, applied.QueuedOperations);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        var storedEntry = await fixture.Db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(4, storedEntry.ProgressEpisodes);
        Assert.Equal(80m, storedEntry.Score);
        Assert.Equal(MediaLibraryStatuses.Current, storedEntry.Status);
        var storedBinding = await fixture.Db.MediaLibraryProviderBindings.AsNoTracking().SingleAsync();
        Assert.Equal(binding.Id, storedBinding.Id);
        Assert.Null(storedBinding.LastSyncedAt);
        Assert.Equal(fixture.Now.AddHours(-2), storedBinding.LastRemoteUpdateAt);
    }

    [Theory]
    [InlineData("different-target-id")]
    [InlineData("target-owned-outside-library")]
    [InlineData("exact-target-with-unowned-conflicting-reference")]
    [InlineData("exact-target-with-reference-owned-elsewhere")]
    public async Task ApplyAsync_RejectsConflictingIdentitiesWithoutExportingTheLocalEntry(string scenario)
    {
        const string anotherTargetId = "anime:1";
        const string anotherSourceId = "110000";
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var hasExactTarget = scenario.StartsWith("exact-target", StringComparison.Ordinal);
        var isOwnedOutsideLibrary = scenario is "target-owned-outside-library"
            or "exact-target-with-reference-owned-elsewhere";
        if (isOwnedOutsideLibrary)
        {
            var outsideEntry = await fixture.SeedEntryAsync(
                includeTargetLink: true, includeExistingLink: true,
                targetMediaId: anotherTargetId, existingMediaId: anotherSourceId);
            fixture.Db.MediaLibraryEntries.Remove(outsideEntry);
            await fixture.Db.SaveChangesAsync();
        }
        await fixture.SeedEntryAsync(
            includeTargetLink: scenario != "target-owned-outside-library", includeExistingLink: true);
        var remote = RemoteItem(hasExactTarget ? InitialSyncFixture.TargetMediaId : anotherTargetId,
            status: MediaLibraryStatuses.Completed, progressEpisodes: 10, remoteUpdatedAt: fixture.Now.AddHours(1));
        remote.CrossReferences = [new()
        {
            ProviderId = InitialSyncFixture.ExistingProviderId,
            ProviderMediaId = hasExactTarget ? anotherSourceId : InitialSyncFixture.ExistingMediaId
        }];
        fixture.Provider.Snapshot = Snapshot(remote);

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, InitialSyncFixture.TargetProviderId, default);
        Assert.Equal(0, preview.WillAdd);
        Assert.Equal(0, preview.WillUpdate);
        Assert.Equal(1, preview.ProviderOnly);
        Assert.Equal(1, preview.NeedsMatching);
        var applied = await fixture.Service.ApplyAsync(
            fixture.User.Id, InitialSyncFixture.TargetProviderId, preview.Fingerprint!, default);

        Assert.Equal(0, applied.QueuedOperations);
        Assert.Empty(await fixture.Db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        Assert.Equal(4, (await fixture.Db.MediaLibraryEntries.AsNoTracking().SingleAsync()).ProgressEpisodes);
    }

    [Fact]
    public async Task ApplyAsync_RejectsPreviewWhenAnOutsideTitleClaimsTheRemoteIdentity()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: false);
        var remote = RemoteItem(progressEpisodes: 10, remoteUpdatedAt: fixture.Now.AddHours(1));
        remote.CrossReferences = [new()
        {
            ProviderId = InitialSyncFixture.ExistingProviderId, ProviderMediaId = InitialSyncFixture.ExistingMediaId
        }];
        fixture.Provider.Snapshot = Snapshot(remote);
        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, InitialSyncFixture.TargetProviderId, default);
        Assert.Equal(1, preview.WillUpdate);

        var outsideEntry = await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Db.MediaLibraryEntries.Remove(outsideEntry);
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<MediaProviderInitialSyncChangedException>(() => fixture.Service.ApplyAsync(
            fixture.User.Id, InitialSyncFixture.TargetProviderId, preview.Fingerprint!, default));
        Assert.Empty(await fixture.Db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task ApplyAsync_PrefersExactIdentityWhenADifferentRemoteIdReferencesTheSameTitle()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: true, includeExistingLink: true);
        var fallback = RemoteItem("anime:1", status: MediaLibraryStatuses.Completed, progressEpisodes: 12,
            remoteUpdatedAt: fixture.Now.AddHours(1));
        fallback.ProviderLibraryEntryId = "wrong-list-entry";
        fallback.CrossReferences = [new()
        {
            ProviderId = InitialSyncFixture.ExistingProviderId, ProviderMediaId = InitialSyncFixture.ExistingMediaId
        }];
        fixture.Provider.Snapshot = Snapshot(fallback, RemoteItem());

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, InitialSyncFixture.TargetProviderId, default);
        Assert.Equal(1, preview.AlreadyAligned);
        Assert.Equal(1, preview.ProviderOnly);
        Assert.Equal(0, preview.NeedsMatching);
        var applied = await fixture.Service.ApplyAsync(
            fixture.User.Id, InitialSyncFixture.TargetProviderId, preview.Fingerprint!, default);

        Assert.Equal(0, applied.QueuedOperations);
        var binding = await fixture.Db.MediaLibraryProviderBindings.SingleAsync();
        Assert.Equal("target-list-entry", binding.ProviderLibraryEntryId);
        Assert.Equal(4, (await fixture.Db.MediaLibraryEntries.AsNoTracking().SingleAsync()).ProgressEpisodes);
    }

    [Fact]
    public async Task ApplyAsync_RemoteOnlyTarget_RemainsUnpersisted()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: false);
        fixture.Provider.Snapshot = Snapshot(RemoteItem());

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.ProviderOnly);

        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);

        Assert.Equal(1, result.ProviderOnly);
        Assert.Equal(0, result.QueuedOperations);
        Assert.Single(await fixture.Db.MediaTitles.ToListAsync());
        Assert.Single(await fixture.Db.MediaLibraryEntries.ToListAsync());
        Assert.DoesNotContain(
            await fixture.Db.MediaProviderLinks.ToListAsync(),
            link => link.Provider == fixture.Provider.ProviderId);
        Assert.Empty(await fixture.Db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task ApplyAsync_UnresolvedCantaroTitle_IsReportedWithoutBindingOrOperation()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: false);
        fixture.Provider.Snapshot = Snapshot();

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.NeedsMatching);
        var unresolved = Assert.Single(preview.UnresolvedTitles);
        Assert.Equal(entry.MediaTitleId, unresolved.MediaTitleId);

        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);

        Assert.Equal(1, result.NeedsMatching);
        Assert.Equal(0, result.QueuedOperations);
        Assert.Empty(await fixture.Db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
        Assert.DoesNotContain(
            await fixture.Db.MediaProviderLinks.ToListAsync(),
            link => link.Provider == fixture.Provider.ProviderId);
    }

    [Fact]
    public async Task ApplyAsync_WhenCanonicalStateChangedAfterPreview_RejectsFingerprint()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            status: entry.Status,
            score: entry.Score,
            progressEpisodes: entry.ProgressEpisodes));
        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        entry.ProgressEpisodes = 5;
        entry.UpdatedAt = fixture.Now.AddMinutes(1);
        await fixture.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<MediaProviderInitialSyncChangedException>(() =>
            fixture.Service.ApplyAsync(
                fixture.User.Id,
                fixture.Provider.ProviderId,
                Assert.IsType<string>(preview.Fingerprint),
                CancellationToken.None));

        Assert.Empty(await fixture.Db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [PostgresTheory]
    [InlineData("inbound")]
    [InlineData("aligned")]
    [InlineData("outbound")]
    public async Task ApplyAsync_RejectsReferenceMovedAfterPlanning(string branch)
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        await using var fixture = await InitialSyncFixture.SeedAsync(db);
        var entry = await fixture.SeedEntryAsync(includeTargetLink: branch == "inbound", includeExistingLink: true);
        var other = await fixture.SeedEntryAsync(includeTargetLink: false, existingMediaId: "154588");
        var item = RemoteItem(progressEpisodes: branch switch { "inbound" => 9, "aligned" => 4, _ => 1 },
            remoteUpdatedAt: branch == "inbound" ? fixture.Now.AddHours(1) : fixture.Now.AddHours(-1));
        item.CrossReferences = [new()
        {
            ProviderId = InitialSyncFixture.ExistingProviderId,
            ProviderMediaId = InitialSyncFixture.ExistingMediaId
        }];
        fixture.Provider.Snapshot = Snapshot(item);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var providerId = fixture.Provider.ProviderId;
        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, providerId, token);
        Assert.Equal(branch == "aligned" ? 1 : 0, preview.AlreadyAligned);
        Assert.Equal(branch == "aligned" ? 0 : 1, preview.WillUpdate);

        var linkService = new MediaLibraryLinkService(db, NullLogger<MediaLibraryLinkService>.Instance);
        var beforeLock = new BeforeApplyLock(async cancellationToken =>
        {
            var removed = await linkService.UnlinkProviderAsync(fixture.User.Id, entry.MediaTitleId,
                InitialSyncFixture.ExistingProviderId, cancellationToken);
            Assert.Equal(MediaLinkResultKind.Success, removed.Kind);
            var moved = await linkService.LinkProviderAsync(fixture.User.Id, other.MediaTitleId,
                InitialSyncFixture.ExistingProviderId, InitialSyncFixture.ExistingMediaId,
                confirmReplacement: true, cancellationToken);
            Assert.Equal(MediaLinkResultKind.Success, moved.Kind);
        });
        await using var applyDb = CreateInterceptedDb(db, beforeLock);
        var service = fixture.CreateService(applyDb);
        await Assert.ThrowsAsync<MediaProviderInitialSyncChangedException>(() =>
            service.ApplyAsync(fixture.User.Id, providerId, Assert.IsType<string>(preview.Fingerprint), token));

        Assert.True(beforeLock.Invoked);
        Assert.Equal(other.MediaTitleId, await db.MediaProviderLinks
            .Where(link => link.Provider == InitialSyncFixture.ExistingProviderId
                && link.ExternalId == InitialSyncFixture.ExistingMediaId)
            .Select(link => link.MediaTitleId).SingleAsync(token));
        var targetOwners = await db.MediaProviderLinks.Where(link => link.Provider == providerId)
            .Select(link => link.MediaTitleId).ToListAsync(token);
        if (branch == "inbound")
        {
            Assert.Equal(entry.MediaTitleId, Assert.Single(targetOwners));
        }
        else
        {
            Assert.Empty(targetOwners);
        }
        Assert.Equal(4, await db.MediaLibraryEntries.Where(row => row.Id == entry.Id)
            .Select(row => row.ProgressEpisodes).SingleAsync(token));
        Assert.Empty(await db.MediaLibraryProviderBindings.ToListAsync(token));
        Assert.Empty(await db.MediaProviderOperations.ToListAsync(token));
    }

    [PostgresFact]
    public async Task ApplyAsync_RejectsAccountReplacedAfterPlanning()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        await using var fixture = await InitialSyncFixture.SeedAsync(db);
        await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(progressEpisodes: 1));
        var providerId = fixture.Provider.ProviderId;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, providerId, token);
        Assert.Equal(1, preview.WillUpdate);

        var beforeLock = new BeforeApplyLock(async cancellationToken =>
        {
            await db.ConnectedServiceAccounts.Where(account => account.Id == fixture.Account.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(account => account.ExternalAccountId, "replacement-viewer"),
                    cancellationToken);
        });
        await using var applyDb = CreateInterceptedDb(db, beforeLock);
        var service = fixture.CreateService(applyDb);
        await Assert.ThrowsAsync<MediaProviderInitialSyncChangedException>(() =>
            service.ApplyAsync(fixture.User.Id, providerId, Assert.IsType<string>(preview.Fingerprint), token));

        Assert.True(beforeLock.Invoked);
        Assert.Empty(await db.MediaLibraryProviderBindings.ToListAsync(token));
        Assert.Empty(await db.MediaProviderOperations.ToListAsync(token));
    }

    [PostgresFact]
    public async Task ApplyAsync_RollsBackImportWhenQueueSaveFails()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        await using var fixture = await InitialSyncFixture.SeedAsync(db);
        var inbound = await fixture.SeedEntryAsync(includeTargetLink: true);
        await fixture.SeedEntryAsync(includeTargetLink: true, targetMediaId: "anime:52992");
        fixture.Provider.Snapshot = Snapshot(RemoteItem(progressEpisodes: 9, remoteUpdatedAt: fixture.Now.AddHours(1)));
        var providerId = fixture.Provider.ProviderId;
        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, providerId, default);
        Assert.Equal(1, preview.WillAdd);
        Assert.Equal(1, preview.WillUpdate);

        var failure = new InvalidOperationException("Injected queue save failure");
        await using var applyDb = CreateInterceptedDb(db, new FailQueueSave(failure));
        var service = fixture.CreateService(applyDb);
        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyAsync(fixture.User.Id, providerId, Assert.IsType<string>(preview.Fingerprint), default));

        Assert.Same(failure, actual);
        Assert.Equal(4, await db.MediaLibraryEntries.Where(row => row.Id == inbound.Id)
            .Select(row => row.ProgressEpisodes).SingleAsync());
        Assert.Empty(await db.MediaLibraryProviderBindings.ToListAsync());
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_PersistsConfirmedSimklWatchHistoryInQueuePayload(bool hasWatchedEpisodes)
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(targetProviderId: "simkl");
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, targetMediaId: "anime:042");
        entry.ProgressEpisodes = 2;
        await fixture.Db.SaveChangesAsync();
        var remoteVersion = fixture.Now.AddHours(-1);
        var remote = RemoteItem("anime:42", progressEpisodes: hasWatchedEpisodes ? 3 : 0, remoteUpdatedAt: remoteVersion);
        if (hasWatchedEpisodes)
        {
            remote.WatchedEpisodes =
            [
                new() { SeasonNumber = 1, EpisodeNumber = 3, WatchedAt = remoteVersion },
                new() { SeasonNumber = 1, EpisodeNumber = 2 },
                new() { EpisodeNumber = 1 }
            ];
        }
        fixture.Provider.Snapshot = SnapshotFor("simkl", remote);

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, "simkl", default);
        var applied = await fixture.Service.ApplyAsync(fixture.User.Id, "simkl", Assert.IsType<string>(preview.Fingerprint), default);

        Assert.Equal(1, applied.QueuedOperations);
        var operation = await fixture.Db.MediaProviderOperations.AsNoTracking().SingleAsync();
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(operation.PayloadJson, SerializerOptions)!;
        Assert.Equal("anime:042", request.ProviderMediaId);
        Assert.True(request.UpdateProgress);
        Assert.Equal(2, request.ProgressEpisodes);
        Assert.Equal(remoteVersion, request.LastKnownRemoteUpdateAt);
        string[] expectedKeys = hasWatchedEpisodes ? ["1:1@", "1:2@", FormattableString.Invariant($"1:3@{remoteVersion.UtcTicks}")] : [];
        Assert.Equal(expectedKeys, request.ConfirmedSimklWatchHistory);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplyAsync_ResolvesSimklAliasOnlyWhenItHasOneOwner(bool ambiguous)
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(targetProviderId: "simkl");
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true, targetMediaId: "anime:042");
        var originalBinding = await fixture.SeedTargetBindingAsync(entry);
        if (ambiguous)
        {
            await fixture.SeedEntryAsync(includeTargetLink: true, targetMediaId: "anime:42");
        }
        fixture.Provider.Snapshot = SnapshotFor("simkl", RemoteItem(providerMediaId: "anime:42",
            progressEpisodes: 9, remoteUpdatedAt: fixture.Now.AddHours(1)));

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, "simkl", default);
        Assert.Equal(ambiguous ? 0 : 1, preview.WillUpdate);
        Assert.Equal(ambiguous ? 1 : 0, preview.ProviderOnly);
        await fixture.Service.ApplyAsync(fixture.User.Id, "simkl", Assert.IsType<string>(preview.Fingerprint), default);

        var binding = await fixture.Db.MediaLibraryProviderBindings.AsNoTracking()
            .Include(row => row.MediaProviderLink).SingleAsync();
        Assert.Equal(originalBinding.Id, binding.Id);
        Assert.Equal("anime:042", binding.MediaProviderLink!.ExternalId);
        Assert.Equal(ambiguous ? 4 : 9, await fixture.Db.MediaLibraryEntries.Where(row => row.Id == entry.Id)
            .Select(row => row.ProgressEpisodes).SingleAsync());
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task PreviewAsync_WithActiveOperation_ReturnsSettlingWithoutReadingTarget()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        var link = await fixture.Db.MediaProviderLinks.SingleAsync(
            candidate => candidate.Provider == fixture.Provider.ProviderId);
        var binding = new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = link.Id,
            ConnectedServiceAccountId = fixture.Account.Id,
            ProviderAccountId = fixture.Account.ExternalAccountId,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        };
        fixture.Db.MediaLibraryProviderBindings.Add(binding);
        fixture.Db.MediaProviderOperations.Add(new MediaProviderOperation
        {
            Id = Guid.NewGuid(),
            MediaLibraryProviderBindingId = binding.Id,
            OperationType = MediaProviderOperationTypes.SyncLibraryState,
            PayloadJson = JsonSerializer.Serialize(new MediaLibraryStateSyncRequest
            {
                ProviderMediaId = InitialSyncFixture.TargetMediaId,
                Status = entry.Status,
                Score = entry.Score,
                ProgressEpisodes = entry.ProgressEpisodes
            }, SerializerOptions),
            Status = MediaProviderOperationStatuses.Pending,
            AttemptCount = 0,
            NextAttemptAt = fixture.Now,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now
        });
        await fixture.Db.SaveChangesAsync();

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("settling", preview.Status);
        Assert.Equal(1, preview.PendingOperations);
        Assert.Equal(0, fixture.Provider.ImportCallCount);
        Assert.Null(preview.Fingerprint);
    }

    [Fact]
    public async Task PreviewAsync_WithNewerProviderState_DoesNotPersistIt()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(includeExistingProvider: true);
        var entry = await fixture.SeedEntryAsync(
            includeTargetLink: true,
            includeExistingLink: true);
        await fixture.SeedExistingBindingAsync(entry);
        var newerRemoteAt = fixture.Now.AddHours(1);
        fixture.ExistingProvider!.Snapshot = SnapshotFor(
            InitialSyncFixture.ExistingProviderId,
            RemoteItem(
                providerMediaId: InitialSyncFixture.ExistingMediaId,
                status: MediaLibraryStatuses.Completed,
                score: 90m,
                progressEpisodes: 28,
                remoteUpdatedAt: newerRemoteAt));
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            status: MediaLibraryStatuses.Completed,
            score: 90m,
            progressEpisodes: 28,
            remoteUpdatedAt: newerRemoteAt));

        // Preview runs in a new request scope after the seed writes.
        fixture.Db.ChangeTracker.Clear();
        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Empty(preview.RefreshedProviderIds);
        Assert.Equal(
            [InitialSyncFixture.TargetProviderId],
            fixture.ImportCallOrder);
        Assert.Equal(1, preview.WillUpdate);
        var persistedEntry = await fixture.Db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Current, persistedEntry.Status);
        Assert.Equal(80m, persistedEntry.Score);
        Assert.Equal(4, persistedEntry.ProgressEpisodes);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task PreviewAsync_WhenExistingProviderNeedsReconciliation_QueuesNothing()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync(includeExistingProvider: true);
        var entry = await fixture.SeedEntryAsync(
            includeTargetLink: true,
            includeExistingLink: true);
        await fixture.SeedExistingBindingAsync(entry);
        fixture.ExistingProvider!.Snapshot = SnapshotFor(
            InitialSyncFixture.ExistingProviderId,
            RemoteItem(
                providerMediaId: InitialSyncFixture.ExistingMediaId,
                status: MediaLibraryStatuses.Completed,
                score: 60m,
                progressEpisodes: 2,
                remoteUpdatedAt: fixture.Now.AddHours(-1)));
        fixture.Provider.Snapshot = Snapshot(RemoteItem());

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal([InitialSyncFixture.TargetProviderId], fixture.ImportCallOrder);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());

        await fixture.Db.Entry(entry).ReloadAsync();
        Assert.Equal(MediaLibraryStatuses.Current, entry.Status);
        Assert.Equal(80m, entry.Score);
        Assert.Equal(4, entry.ProgressEpisodes);
    }

    [Fact]
    public async Task PreviewAsync_MalProjectedScoreMatchesRemoteTenPointScale()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        entry.Score = 85m;
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(score: 90m));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(0, preview.WillUpdate);
        Assert.Equal(1, preview.AlreadyAligned);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task PreviewAsync_MatchingProgressWithScoreMismatch_QueuesMetadataOnlySync()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(score: 70m, progressEpisodes: 4));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.WillUpdate);

        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);

        Assert.Equal(1, result.QueuedOperations);
        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(
            operation.PayloadJson,
            SerializerOptions);
        Assert.NotNull(request);
        Assert.False(request.UpdateProgress);
        Assert.Equal(4, request.ProgressEpisodes);
    }

    [Fact]
    public async Task PreviewAsync_NonContiguousRemoteProgress_DoesNotRewriteAggregateProgress()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            progressEpisodes: 1,
            hasNonContiguousProgress: true));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(0, preview.WillUpdate);
        Assert.Equal(1, preview.AlreadyAligned);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task PreviewAsync_UsesPreviouslyAppliedProviderStatusAsAligned()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        var binding = await fixture.SeedTargetBindingAsync(entry);
        binding.LastRemoteUpdateAt = fixture.Now.AddHours(2);
        binding.LastRequestedStatus = MediaLibraryStatuses.Current;
        binding.LastAppliedStatus = MediaLibraryStatuses.Completed;
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(
            status: MediaLibraryStatuses.Completed,
            remoteUpdatedAt: fixture.Now.AddHours(1)));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(0, preview.WillUpdate);
        Assert.Equal(1, preview.AlreadyAligned);
        await fixture.Db.Entry(entry).ReloadAsync();
        Assert.Equal(MediaLibraryStatuses.Current, entry.Status);
        Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task PreviewAsync_SkipsMediaKindsUnsupportedByProvider()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        fixture.Provider.SupportedMediaKinds = new HashSet<string>
        {
            MediaKinds.Anime,
            MediaKinds.Movie,
            MediaKinds.Series
        };
        await fixture.SeedEntryAsync(includeTargetLink: false, mediaKind: MediaKinds.Anime);
        await fixture.SeedEntryAsync(includeTargetLink: false, mediaKind: MediaKinds.Manga);

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, preview.NeedsMatching);
        Assert.Equal(MediaKinds.Anime, Assert.Single(preview.UnresolvedTitles).MediaKind);
    }

    [Fact]
    public async Task ApplyAsync_ScoreChangePreservesPreviouslyAcceptedStatusAndEpisodeHistory()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        entry.Status = MediaLibraryStatuses.Completed;
        var binding = await fixture.SeedTargetBindingAsync(entry);
        binding.LastRequestedStatus = MediaLibraryStatuses.Completed;
        binding.LastAppliedStatus = MediaLibraryStatuses.Current;
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(status: MediaLibraryStatuses.Current, score: 60m));

        var preview = await fixture.Service.PreviewAsync(fixture.User.Id, fixture.Provider.ProviderId, CancellationToken.None);
        Assert.Equal(1, preview.WillUpdate);
        await fixture.Service.ApplyAsync(fixture.User.Id, fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint), CancellationToken.None);

        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(operation.PayloadJson, SerializerOptions)!;
        Assert.False(request.UpdateStatus);
        Assert.False(request.UpdateProgress);
        Assert.Equal(MediaLibraryStatuses.Completed, request.Status);
        Assert.Equal(80m, request.Score);
    }

    [Fact]
    public async Task PreviewAsync_EmptyCantaroLibrary_RequiresInboundImport()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem());

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);

        Assert.Equal("import-required", preview.Status);
        Assert.Equal(1, preview.ProviderOnly);
        Assert.Null(preview.Fingerprint);
        Assert.Empty(await fixture.Db.MediaTitles.ToListAsync());
    }

    [Fact]
    public async Task ApplyAsync_HistoricalFailure_DoesNotBlockFreshAttempt()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        var entry = await fixture.SeedEntryAsync(includeTargetLink: true);
        var binding = await fixture.SeedTargetBindingAsync(entry);
        fixture.Db.MediaProviderOperations.Add(new MediaProviderOperation
        {
            Id = Guid.NewGuid(),
            MediaLibraryProviderBindingId = binding.Id,
            OperationType = MediaProviderOperationTypes.SyncLibraryState,
            PayloadJson = "{}",
            Status = MediaProviderOperationStatuses.Failed,
            AttemptCount = 4,
            LastError = "Earlier failure",
            CreatedAt = fixture.Now.AddHours(-1),
            UpdatedAt = fixture.Now.AddHours(-1)
        });
        await fixture.Db.SaveChangesAsync();
        fixture.Provider.Snapshot = Snapshot(RemoteItem(progressEpisodes: 1));

        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);
        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);

        Assert.Equal("ready", preview.Status);
        Assert.Equal(1, result.QueuedOperations);
        Assert.Equal(2, await fixture.Db.MediaProviderOperations.CountAsync());
        Assert.Single(await fixture.Db.MediaProviderOperations
            .Where(operation => operation.Status == MediaProviderOperationStatuses.Pending)
            .ToListAsync());
    }

    [Fact]
    public async Task GetProgressAsync_TracksOnlyTheAppliedBatch()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(progressEpisodes: 1));
        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);
        var result = await fixture.Service.ApplyAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            Assert.IsType<string>(preview.Fingerprint),
            CancellationToken.None);
        var batchId = Assert.IsType<Guid>(result.BatchId);

        var running = await fixture.Service.GetProgressAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            batchId,
            CancellationToken.None);
        Assert.Equal("running", running.Status);

        var operation = await fixture.Db.MediaProviderOperations.SingleAsync();
        operation.Status = MediaProviderOperationStatuses.Failed;
        await fixture.Db.SaveChangesAsync();
        var failed = await fixture.Service.GetProgressAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            batchId,
            CancellationToken.None);
        Assert.Equal("failed", failed.Status);
        Assert.Equal(1, failed.FailedOperations);
    }

    [Fact]
    public async Task ApplyAsync_ConcurrentRequests_QueuesOnlyOneBatch()
    {
        await using var fixture = await InitialSyncFixture.CreateAsync();
        await fixture.SeedEntryAsync(includeTargetLink: true);
        fixture.Provider.Snapshot = Snapshot(RemoteItem(progressEpisodes: 1));
        var preview = await fixture.Service.PreviewAsync(
            fixture.User.Id,
            fixture.Provider.ProviderId,
            CancellationToken.None);
        var fingerprint = Assert.IsType<string>(preview.Fingerprint);

        async Task<string> ApplyOnceAsync()
        {
            try
            {
                await fixture.Service.ApplyAsync(
                    fixture.User.Id,
                    fixture.Provider.ProviderId,
                    fingerprint,
                    CancellationToken.None);
                return "queued";
            }
            catch (MediaProviderInitialSyncNotReadyException)
            {
                return "not-ready";
            }
        }

        var outcomes = await Task.WhenAll(ApplyOnceAsync(), ApplyOnceAsync());

        Assert.Equal(1, outcomes.Count(outcome => outcome == "queued"));
        Assert.Equal(1, outcomes.Count(outcome => outcome == "not-ready"));
        Assert.Single(await fixture.Db.MediaProviderOperations.ToListAsync());
    }

    private static MediaProviderLibraryImportResult Snapshot(params MediaProviderLibraryItem[] items)
        => SnapshotFor(InitialSyncFixture.TargetProviderId, items);

    private static MediaProviderLibraryImportResult SnapshotFor(
        string providerId,
        params MediaProviderLibraryItem[] items)
        => new()
        {
            ProviderId = providerId,
            ImportedAt = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero),
            Items = items
        };

    private static MediaProviderLibraryItem RemoteItem(
        string providerMediaId = InitialSyncFixture.TargetMediaId,
        string status = MediaLibraryStatuses.Current,
        decimal? score = 80m,
        int? progressEpisodes = 4,
        DateTimeOffset? remoteUpdatedAt = null,
        bool hasNonContiguousProgress = false)
        => new()
        {
            ProviderMediaId = providerMediaId,
            ProviderLibraryEntryId = "target-list-entry",
            Title = "Frieren: Beyond Journey's End",
            MediaKind = MediaKinds.Anime,
            EpisodeCount = 28,
            Status = status,
            Score = score,
            ProgressEpisodes = progressEpisodes,
            HasNonContiguousProgress = hasNonContiguousProgress,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode,
            LastRemoteUpdateAt = remoteUpdatedAt
                ?? new DateTimeOffset(2026, 8, 24, 9, 0, 0, TimeSpan.Zero)
        };

    private static ApplicationDbContext CreateInterceptedDb(ApplicationDbContext db, IInterceptor interceptor) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>((DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>())
            .AddInterceptors(interceptor).Options);

    private sealed class BeforeApplyLock(Func<CancellationToken, Task> change) : DbCommandInterceptor
    {
        public bool Invoked { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Invoked && command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                Invoked = true;
                await change(cancellationToken);
            }
            return result;
        }
    }

    private sealed class FailQueueSave(InvalidOperationException failure) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<MediaProviderOperation>().Any(row => row.State == EntityState.Added))
            {
                throw failure;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class InitialSyncFixture : IAsyncDisposable
    {
        public const string TargetProviderId = "myanimelist";
        public const string TargetMediaId = "anime:52991";
        public const string ExistingProviderId = "anilist";
        public const string ExistingMediaId = "154587";

        private readonly SqliteConnection? _connection;

        private InitialSyncFixture(
            SqliteConnection? connection,
            ApplicationDbContext db,
            User user,
            ConnectedServiceAccount account,
            FakeMediaProvider provider,
            ConnectedServiceAccount? existingAccount,
            FakeMediaProvider? existingProvider,
            MediaProviderInitialSyncService service,
            List<string> importCallOrder,
            DateTimeOffset now)
        {
            _connection = connection;
            Db = db;
            User = user;
            Account = account;
            Provider = provider;
            ExistingAccount = existingAccount;
            ExistingProvider = existingProvider;
            Service = service;
            ImportCallOrder = importCallOrder;
            Now = now;
        }

        public ApplicationDbContext Db { get; }
        public User User { get; }
        public ConnectedServiceAccount Account { get; }
        public FakeMediaProvider Provider { get; }
        public ConnectedServiceAccount? ExistingAccount { get; }
        public FakeMediaProvider? ExistingProvider { get; }
        public MediaProviderInitialSyncService Service { get; }
        public List<string> ImportCallOrder { get; }
        public DateTimeOffset Now { get; }

        public static async Task<InitialSyncFixture> CreateAsync(
            bool includeExistingProvider = false, string targetProviderId = TargetProviderId)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options);
            await db.Database.EnsureCreatedAsync();
            return await SeedAsync(db, includeExistingProvider, targetProviderId, connection);
        }

        public static async Task<InitialSyncFixture> SeedAsync(ApplicationDbContext db,
            bool includeExistingProvider = false, string targetProviderId = TargetProviderId,
            SqliteConnection? connection = null)
        {
            var now = new DateTimeOffset(2026, 8, 24, 10, 0, 0, TimeSpan.Zero);
            var user = TestUserFactory.Create(941, "initial-sync@example.test");
            var account = new ConnectedServiceAccount
            {
                Id = 1941,
                UserId = user.Id,
                Service = targetProviderId,
                ExternalAccountId = "target-viewer",
                CreatedAt = now.UtcDateTime,
                UpdatedAt = now.UtcDateTime
            };
            ConnectedServiceAccount? existingAccount = null;
            if (includeExistingProvider)
            {
                existingAccount = new ConnectedServiceAccount
                {
                    Id = 1942,
                    UserId = user.Id,
                    Service = ExistingProviderId,
                    ExternalAccountId = "existing-viewer",
                    CreatedAt = now.UtcDateTime,
                    UpdatedAt = now.UtcDateTime
                };
            }
            db.AddRange(user, account);
            if (existingAccount is not null)
            {
                db.ConnectedServiceAccounts.Add(existingAccount);
            }
            await db.SaveChangesAsync();

            var importCallOrder = new List<string>();
            var provider = new FakeMediaProvider(db, account.Id, targetProviderId, importCallOrder)
            {
                Snapshot = SnapshotFor(targetProviderId)
            };
            FakeMediaProvider? existingProvider = null;
            if (existingAccount is not null)
            {
                existingProvider = new FakeMediaProvider(
                    db,
                    existingAccount.Id,
                    ExistingProviderId,
                    importCallOrder)
                {
                    Snapshot = SnapshotFor(ExistingProviderId)
                };
            }
            var service = CreateService(db, provider, existingProvider);
            return new InitialSyncFixture(
                connection,
                db,
                user,
                account,
                provider,
                existingAccount,
                existingProvider,
                service,
                importCallOrder,
                now);
        }

        public MediaProviderInitialSyncService CreateService(ApplicationDbContext db) =>
            CreateService(db, Provider, ExistingProvider);

        private static MediaProviderInitialSyncService CreateService(
            ApplicationDbContext db, FakeMediaProvider provider, FakeMediaProvider? existingProvider)
        {
            var registry = new MediaProviderRegistry(existingProvider is null ? [provider] : [provider, existingProvider]);
            var importService = new MediaLibraryImportService(
                db,
                new MediaLibraryEventHub(),
                new MediaCatalogCanonicalizationService(
                    (DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>(),
                    NullLogger<MediaCatalogCanonicalizationService>.Instance),
                NullLogger<MediaLibraryImportService>.Instance);
            return new MediaProviderInitialSyncService(db, registry, importService, new MediaProviderInitialSyncGate());
        }

        public async Task<MediaLibraryEntry> SeedEntryAsync(
            bool includeTargetLink,
            bool includeExistingLink = false,
            string mediaKind = MediaKinds.Anime,
            string targetMediaId = TargetMediaId,
            string existingMediaId = ExistingMediaId)
        {
            var title = new MediaTitle
            {
                Id = Guid.NewGuid(),
                CanonicalTitle = "Frieren: Beyond Journey's End",
                MediaKind = mediaKind,
                EpisodeCount = mediaKind == MediaKinds.Anime ? 28 : null,
                ChapterCount = mediaKind == MediaKinds.Manga ? 28 : null,
                SupportsEpisodeProgress = mediaKind == MediaKinds.Anime,
                SupportsChapterProgress = mediaKind == MediaKinds.Manga,
                PrimaryProgressDimension = mediaKind == MediaKinds.Manga
                    ? MediaProgressDimensions.Chapter
                    : MediaProgressDimensions.Episode,
                ReleaseStatusDimension = mediaKind == MediaKinds.Manga
                    ? MediaProgressDimensions.Chapter
                    : MediaProgressDimensions.Episode,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            var entry = new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = User.Id,
                MediaTitleId = title.Id,
                Status = MediaLibraryStatuses.Current,
                Score = 80m,
                ProgressEpisodes = 4,
                LastLocalEditAt = Now,
                LastMutationSource = MediaMutationSources.UserProgressUpdate,
                CreatedAt = Now,
                UpdatedAt = Now,
                MediaTitle = title
            };
            if (includeTargetLink)
            {
                AddProviderLink(title, Account.Service, targetMediaId);
            }
            if (!includeTargetLink || includeExistingLink)
            {
                AddProviderLink(title, ExistingProviderId, mediaKind == MediaKinds.Manga ? "manga:999" : existingMediaId);
            }
            title.LibraryEntries.Add(entry);
            Db.AddRange(title, entry);
            await Db.SaveChangesAsync();
            return entry;
        }

        public async Task<MediaLibraryProviderBinding> SeedExistingBindingAsync(MediaLibraryEntry entry)
        {
            var account = ExistingAccount
                ?? throw new InvalidOperationException("The fixture has no existing provider account.");
            var link = await Db.MediaProviderLinks.SingleAsync(candidate =>
                candidate.MediaTitleId == entry.MediaTitleId
                && candidate.Provider == ExistingProviderId);
            var binding = new MediaLibraryProviderBinding
            {
                Id = Guid.NewGuid(),
                MediaLibraryEntryId = entry.Id,
                MediaProviderLinkId = link.Id,
                ConnectedServiceAccountId = account.Id,
                ProviderAccountId = account.ExternalAccountId,
                LastRemoteUpdateAt = Now.AddHours(-2),
                CreatedAt = Now,
                UpdatedAt = Now
            };
            Db.MediaLibraryProviderBindings.Add(binding);
            await Db.SaveChangesAsync();
            return binding;
        }

        public async Task<MediaLibraryProviderBinding> SeedTargetBindingAsync(MediaLibraryEntry entry)
        {
            var link = await Db.MediaProviderLinks.SingleAsync(candidate =>
                candidate.MediaTitleId == entry.MediaTitleId
                && candidate.Provider == Account.Service);
            var binding = new MediaLibraryProviderBinding
            {
                Id = Guid.NewGuid(),
                MediaLibraryEntryId = entry.Id,
                MediaProviderLinkId = link.Id,
                ConnectedServiceAccountId = Account.Id,
                ProviderAccountId = Account.ExternalAccountId,
                LastRemoteUpdateAt = Now.AddHours(-2),
                CreatedAt = Now,
                UpdatedAt = Now
            };
            Db.MediaLibraryProviderBindings.Add(binding);
            await Db.SaveChangesAsync();
            return binding;
        }

        private void AddProviderLink(MediaTitle title, string providerId, string providerMediaId)
        {
            title.ProviderLinks.Add(new MediaProviderLink
            {
                Id = Guid.NewGuid(),
                MediaTitleId = title.Id,
                Provider = providerId,
                ExternalId = providerMediaId,
                LinkSource = MediaMappingSources.Imported,
                CreatedAt = Now,
                UpdatedAt = Now,
                MediaTitle = title
            });
        }

        public async ValueTask DisposeAsync()
        {
            if (_connection is not null)
            {
                await Db.DisposeAsync();
                await _connection.DisposeAsync();
            }
        }
    }

    private sealed class FakeMediaProvider(
        ApplicationDbContext db,
        int accountId,
        string providerId,
        List<string> importCallOrder) : IMediaProvider
    {
        private readonly string _providerId = providerId;
        private readonly List<string> _importCallOrder = importCallOrder;

        public string ProviderId => _providerId;
        public required MediaProviderLibraryImportResult Snapshot { get; set; }
        public int ImportCallCount { get; private set; }
        public MediaLibraryStateSyncRequest? LastWrite { get; private set; }
        public IReadOnlySet<string>? SupportedMediaKinds { get; set; }

        public bool SupportsMediaKind(string mediaKind)
            => SupportedMediaKinds is null || SupportedMediaKinds.Contains(mediaKind);

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(
            int userId,
            CancellationToken cancellationToken = default)
            => db.ConnectedServiceAccounts.SingleOrDefaultAsync(
                account => account.Id == accountId && account.UserId == userId, cancellationToken);

        public string GetAuthorizationUrl(string redirectUri, string state, string codeChallenge)
            => throw new NotSupportedException();

        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(
            int userId,
            string authorizationCode,
            string redirectUri,
            string codeVerifier,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task DisconnectAsync(int userId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderLibraryImportResult> ImportLibraryAsync(
            int userId,
            CancellationToken cancellationToken)
        {
            ImportCallCount++;
            _importCallOrder.Add(ProviderId);
            return Task.FromResult(Snapshot);
        }

        public Task<IReadOnlyList<MediaProviderSearchResult>> SearchAsync(
            int userId,
            MediaCatalogSearchRequest request,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderTitleDetails?> GetTitleDetailsAsync(
            int userId,
            string providerMediaId,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderMutationResult> UpdateProgressAsync(
            int userId,
            MediaProgressUpdateRequest request,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderMutationResult> UpdateStatusAsync(
            int userId,
            MediaStatusUpdateRequest request,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderMutationResult> UpdateScoreAsync(
            int userId,
            MediaScoreUpdateRequest request,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<MediaProviderMutationResult> SyncLibraryStateAsync(
            int userId, MediaLibraryStateSyncRequest request, CancellationToken cancellationToken)
        {
            LastWrite = request;
            return Task.FromResult(new MediaProviderMutationResult
            {
                ProviderId = ProviderId,
                ProviderMediaId = request.ProviderMediaId,
                AppliedAt = DateTimeOffset.UtcNow
            });
        }

        public Task<MediaReleaseMetadata?> GetReleaseMetadataAsync(
            int userId,
            string providerMediaId,
            CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
