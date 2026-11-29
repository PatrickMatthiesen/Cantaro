using System.Data;
using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaLibraryImportServiceTests
{
    [Fact]
    public async Task ImportAsync_CreatesCanonicalTitleViewerStateAndProviderBinding()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 201);
        var now = DateTimeOffset.UtcNow;

        var result = await MakeService(db).ImportAsync(
            user.Id,
            account,
            MakeImport(now, progress: 12),
            CancellationToken.None);

        Assert.Equal(1, result.CreatedTitles);
        Assert.Equal(1, result.CreatedEntries);
        var title = await db.MediaTitles.SingleAsync();
        var link = await db.MediaProviderLinks.SingleAsync();
        var entry = await db.MediaLibraryEntries.SingleAsync();
        var binding = await db.MediaLibraryProviderBindings
            .Include(item => item.ProviderListMemberships)
            .SingleAsync();
        Assert.Equal("Frieren", title.CanonicalTitle);
        Assert.Equal(["Frieren: Beyond Journey's End", "Sousou no Frieren"], title.Synonyms);
        Assert.Equal("TV", title.Format);
        Assert.Equal("https://example.test/poster.jpg", title.PosterUrl);
        Assert.Equal(title.Id, link.MediaTitleId);
        Assert.Equal(title.Id, entry.MediaTitleId);
        Assert.Equal(12, entry.ProgressEpisodes);
        Assert.Equal(87.5m, entry.Score);
        Assert.Equal(entry.Id, binding.MediaLibraryEntryId);
        Assert.Equal(link.Id, binding.MediaProviderLinkId);
        Assert.Equal(account.Id, binding.ConnectedServiceAccountId);
        Assert.Equal(["Favorites"], binding.ProviderListMemberships.Select(item => item.Name));
    }

    [Fact]
    public async Task ImportAsync_ReusesGlobalTitleForDifferentUsers()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var first = await SeedAccountAsync(db, 202);
        var second = await SeedAccountAsync(db, 203);
        var service = MakeService(db);

        await service.ImportAsync(first.User.Id, first.Account, MakeImport(DateTimeOffset.UtcNow, 4), CancellationToken.None);
        await service.ImportAsync(second.User.Id, second.Account, MakeImport(DateTimeOffset.UtcNow.AddMinutes(1), 9), CancellationToken.None);

        Assert.Equal(1, await db.MediaTitles.CountAsync());
        Assert.Equal(1, await db.MediaProviderLinks.CountAsync());
        Assert.Equal(2, await db.MediaLibraryEntries.CountAsync());
        Assert.Equal(2, await db.MediaLibraryProviderBindings.CountAsync());
        Assert.Equal([4, 9], await db.MediaLibraryEntries.OrderBy(item => item.UserId)
            .Select(item => item.ProgressEpisodes!.Value).ToListAsync());
    }

    [Fact]
    public async Task ImportAsync_DoesNotOverwriteViewerProgressWithOlderRemoteState()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 204);
        var service = MakeService(db);
        var now = DateTimeOffset.UtcNow;
        await service.ImportAsync(user.Id, account, MakeImport(now, 10, now), CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        entry.ProgressEpisodes = 11;
        entry.LastLocalEditAt = now.AddMinutes(2);
        await db.SaveChangesAsync();

        await service.ImportAsync(
            user.Id,
            account,
            MakeImport(now.AddMinutes(3), 5, now.AddMinutes(-1)),
            CancellationToken.None);

        Assert.Equal(11, (await db.MediaLibraryEntries.SingleAsync()).ProgressEpisodes);
        var binding = await db.MediaLibraryProviderBindings.SingleAsync();
        Assert.Equal(now, binding.LastRemoteUpdateAt);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ImportAsync_AppliesNewerAniListProgressEvenIfVersionWasAlreadySeen(bool previouslySeen, bool hasLocalEdit)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 214);
        var service = MakeService(db);
        var oldEdit = DateTimeOffset.UtcNow.AddDays(-10);
        var remoteEdit = oldEdit.AddDays(2);
        await service.ImportAsync(user.Id, account, MakeImport(oldEdit, 0, oldEdit), CancellationToken.None);
        var entry = await db.MediaLibraryEntries.SingleAsync();
        entry.Status = MediaLibraryStatuses.Planned;
        entry.LastLocalEditAt = hasLocalEdit ? oldEdit : null;
        var binding = await db.MediaLibraryProviderBindings.SingleAsync();
        if (previouslySeen)
            binding.LastRemoteUpdateAt = remoteEdit;
        else
            db.MediaLibraryProviderBindings.Remove(binding);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var appliedAt = remoteEdit.AddHours(2);
        await service.ImportAsync(user.Id, account, MakeImport(appliedAt, 18, remoteEdit), CancellationToken.None);
        await service.ImportAsync(user.Id, account, MakeImport(appliedAt.AddHours(1), 18, remoteEdit), CancellationToken.None);

        var persisted = await db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Current, persisted.Status);
        Assert.Equal(18, persisted.ProgressEpisodes);
        Assert.Equal(appliedAt, persisted.UpdatedAt);
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task ImportAsync_ClampsImpossibleRemoteEpisodeProgressToKnownTotal()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 205);
        var now = DateTimeOffset.UtcNow;

        await MakeService(db).ImportAsync(
            user.Id,
            account,
            MakeImport(now, progress: 35),
            CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        Assert.Equal(28, entry.ProgressEpisodes);
        Assert.Equal(28, (await db.MediaTitles.SingleAsync()).TotalKnownCount);
    }

    [Fact]
    public async Task ImportAsync_NonContiguousRemoteProgress_DoesNotFanOutAggregateProgress()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, sourceAccount) = await SeedAccountAsync(db, 206);
        var service = MakeService(db);
        var initialImportAt = DateTimeOffset.UtcNow;
        await service.ImportAsync(
            user.Id,
            sourceAccount,
            MakeImport(initialImportAt, progress: 10, remoteUpdatedAt: initialImportAt),
            CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        var title = await db.MediaTitles.SingleAsync();
        var targetAccount = new ConnectedServiceAccount
        {
            Id = 1206,
            UserId = user.Id,
            Service = "myanimelist",
            ExternalAccountId = "viewer-206-target",
            CreatedAt = initialImportAt.UtcDateTime,
            UpdatedAt = initialImportAt.UtcDateTime
        };
        var targetLink = new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = title.Id,
            Provider = "myanimelist",
            ExternalId = "anime:52991",
            LinkSource = MediaMappingSources.Imported,
            CreatedAt = initialImportAt,
            UpdatedAt = initialImportAt
        };
        var targetBinding = new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = targetLink.Id,
            ConnectedServiceAccountId = targetAccount.Id,
            ProviderAccountId = targetAccount.ExternalAccountId,
            LastRemoteUpdateAt = initialImportAt,
            CreatedAt = initialImportAt,
            UpdatedAt = initialImportAt
        };
        db.AddRange(targetAccount, targetLink, targetBinding);
        await db.SaveChangesAsync();

        var newerImportAt = initialImportAt.AddMinutes(2);
        await service.ImportAsync(
            user.Id,
            sourceAccount,
            MakeImport(
                newerImportAt,
                progress: 15,
                remoteUpdatedAt: newerImportAt,
                hasNonContiguousProgress: true),
            CancellationToken.None);

        Assert.Equal(15, (await db.MediaLibraryEntries.AsNoTracking().SingleAsync()).ProgressEpisodes);
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task ImportAsync_FirstSimklImport_PreservesCompletedAniListHistoryDespiteNewerActivityTime()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, anilistAccount) = await SeedAccountAsync(db, 207);
        var service = MakeService(db);
        var now = DateTimeOffset.UtcNow;
        var anilistImport = MakeImport(now.AddDays(-30), progress: 28);
        anilistImport.Items[0].Status = MediaLibraryStatuses.Completed;
        await service.ImportAsync(user.Id, anilistAccount, anilistImport, CancellationToken.None);

        var simklAccount = new ConnectedServiceAccount
        {
            Id = 1207,
            UserId = user.Id,
            Service = "simkl",
            ExternalAccountId = "viewer-207-simkl",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        db.ConnectedServiceAccounts.Add(simklAccount);
        await db.SaveChangesAsync();

        // This timestamp can reflect recent account activity, while this title's
        // actual viewing history is old. First import must not trust it as a
        // reason to replace the completed canonical entry.
        var simklImport = MakeImport(now, progress: 5, remoteUpdatedAt: now);
        simklImport.ProviderId = "simkl";
        var simklItem = simklImport.Items[0];
        simklItem.ProviderMediaId = "anime:42";
        simklItem.Status = MediaLibraryStatuses.Current;
        simklItem.Score = 20m;
        simklItem.CrossReferences = [new MediaProviderCrossReference
        {
            ProviderId = "anilist",
            ProviderMediaId = "154587"
        }];

        await service.ImportAsync(user.Id, simklAccount, simklImport, CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Completed, entry.Status);
        Assert.Equal(28, entry.ProgressEpisodes);
        Assert.Equal(87.5m, entry.Score);
        Assert.Equal(MediaMutationSources.ProviderImport, entry.LastMutationSource);
        Assert.Null(entry.LastLocalEditAt);
        Assert.Equal(2, await db.MediaLibraryProviderBindings.CountAsync());
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());

        simklImport.ImportedAt = now.AddMinutes(10);
        simklItem.LastRemoteUpdateAt = now.AddMinutes(10);
        simklItem.Status = MediaLibraryStatuses.Completed;
        simklItem.ProgressEpisodes = 28;
        simklItem.Score = 95m;
        await service.ImportAsync(user.Id, simklAccount, simklImport, CancellationToken.None);

        Assert.Equal(95m, (await db.MediaLibraryEntries.AsNoTracking().SingleAsync()).Score);
        var fanOut = await db.MediaProviderOperations.SingleAsync();
        Assert.Equal(MediaProviderOperationTypes.ImportFanOutScore, fanOut.OperationType);
    }

    [Fact]
    public async Task ImportAsync_ConfirmedSyncRejectsAnIdentityNowResolvedToAnotherTitle()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 211);
        var service = MakeService(db);
        var now = DateTimeOffset.UtcNow;
        var approvedTitle = MakeImport(now, 4, now);
        approvedTitle.Items[0].ProviderMediaId = "154588";
        await service.ImportAsync(user.Id, account, approvedTitle, default);
        var approvedTitleId = await db.MediaLibraryEntries.Select(entry => entry.MediaTitleId).SingleAsync();

        await service.ImportAsync(user.Id, account, MakeImport(now, 5, now), default);
        var currentOwner = await db.MediaProviderLinks.AsNoTracking().SingleAsync(link => link.ExternalId == "154587");
        var remote = MakeImport(now.AddHours(1), 10, now.AddHours(1));

        await Assert.ThrowsAsync<MediaProviderInitialSyncChangedException>(() =>
            service.ImportAsync(user.Id, account, remote, default, fanOutChanges: false,
                expectedTitleIds: new Dictionary<MediaCatalogIdentity, Guid>
                {
                    [MediaCatalogIdentity.Create(remote.ProviderId, remote.Items[0].ProviderMediaId)] = approvedTitleId
                }));

        Assert.Equal(5, await db.MediaLibraryEntries.AsNoTracking()
            .Where(entry => entry.MediaTitleId == currentOwner.MediaTitleId)
            .Select(entry => entry.ProgressEpisodes).SingleAsync());
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportAsync_SimklImportCommitsBindingBeforeConcurrentRelinkChecksIt(bool confirmed)
    {
        const string provider = "simkl";
        const string originalId = "anime:42";
        const string replacementId = "anime:43";
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var (linkEditor, editorAccount) = await SeedAccountAsync(db, 212, provider);
        var (importUser, importAccount) = await SeedAccountAsync(db, 213, provider);
        var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var import = MakeImport(now, 4);
        import.ProviderId = provider;
        import.Items[0].ProviderMediaId = originalId;
        await MakeService(db).ImportAsync(linkEditor.Id, editorAccount, import, default);
        var link = await db.MediaProviderLinks.SingleAsync();
        db.Remove(await db.MediaLibraryProviderBindings.SingleAsync());
        await db.SaveChangesAsync();
        // The editor still has a library entry, and the incoming import can create its own history.
        import.ImportedAt = now.AddHours(1);
        import.Items[0].LastRemoteUpdateAt = import.ImportedAt;
        import.Items[0].ProgressEpisodes = 9;

        var options = (DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>();
        var importSave = new ImportSavePause();
        await using var importDb = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(options)
            .AddInterceptors(importSave).Options);
        var relinkLock = new MappingLockAttempt();
        await using var relinkDb = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(options)
            .AddInterceptors(relinkLock).Options);
        var linkService = new MediaLibraryLinkService(relinkDb, NullLogger<MediaLibraryLinkService>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var expectedTitleIds = confirmed
            ? new Dictionary<MediaCatalogIdentity, Guid>
            {
                [MediaCatalogIdentity.Create(provider, originalId)] = link.MediaTitleId
            }
            : null;
        var importing = MakeService(importDb).ImportAsync(importUser.Id, importAccount, import, token,
            fanOutChanges: !confirmed, expectedTitleIds: expectedTitleIds);
        Task<MediaLinkResult>? relinking = null;
        try
        {
            var importPid = await importSave.Pid.Task.WaitAsync(token);
            relinking = linkService.LinkProviderAsync(linkEditor.Id, link.MediaTitleId, provider, replacementId,
                confirmReplacement: true, token);
            Assert.Same(relinkLock.Pid.Task, await Task.WhenAny(relinkLock.Pid.Task, relinking).WaitAsync(token));
            Assert.NotNull(importPid);
            var relinkPid = await relinkLock.Pid.Task;
            while (!relinking.IsCompleted && !await db.Database.SqlQuery<bool>($"""
                SELECT {importPid.Value} = ANY(pg_blocking_pids({relinkPid})) AS "Value"
                """).SingleAsync(token))
            {
                await Task.Delay(10, token);
            }
            Assert.False(relinking.IsCompleted);
        }
        finally
        {
            importSave.Resume.TrySetResult();
            if (relinking is not null)
            {
                await Task.WhenAll(importing, relinking);
            }
            else
            {
                await importing;
            }
        }

        Assert.NotNull(relinking);
        var relinkResult = await relinking;
        Assert.Equal(MediaLinkResultKind.LinkInUse, relinkResult.Kind);
        Assert.Equal(originalId, relinkResult.CurrentProviderMediaId);
        var binding = await db.MediaLibraryProviderBindings.AsNoTracking().Include(row => row.MediaLibraryEntry)
            .SingleAsync(token);
        Assert.Equal(importAccount.Id, binding.ConnectedServiceAccountId);
        Assert.Equal(import.ImportedAt, binding.LastRemoteUpdateAt);
        Assert.Equal(link.Id, binding.MediaProviderLinkId);
        var importedEntry = Assert.IsType<MediaLibraryEntry>(binding.MediaLibraryEntry);
        Assert.Equal(importUser.Id, importedEntry.UserId);
        Assert.Equal(link.MediaTitleId, importedEntry.MediaTitleId);
        Assert.Equal(9, importedEntry.ProgressEpisodes);
        var persistedLink = await db.MediaProviderLinks.AsNoTracking().SingleAsync(token);
        Assert.Equal(link.Id, persistedLink.Id);
        Assert.Equal(originalId, persistedLink.ExternalId);
    }

    [PostgresFact]
    public async Task ImportAsync_SimklAccountSwitchWhileWaitingForMappingLockDiscardsFetchedLibrary()
    {
        const string provider = "simkl";
        const string replacementAccountId = "viewer-b";
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var (user, account) = await SeedAccountAsync(db, 214, provider);
        var anilistAccount = new ConnectedServiceAccount
        {
            UserId = user.Id,
            Service = "anilist",
            ExternalAccountId = "viewer-214-anilist"
        };
        db.Add(anilistAccount);
        await db.SaveChangesAsync();

        var originalAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var seed = MakeImport(originalAt, progress: 4);
        seed.ProviderId = provider;
        seed.Items[0].ProviderMediaId = "anime:42";
        var service = MakeService(db);
        await service.ImportAsync(user.Id, account, seed, default);
        var anilistImport = MakeImport(originalAt, progress: 4);
        anilistImport.Items[0].CrossReferences =
        [
            new() { ProviderId = provider, ProviderMediaId = "anime:42" }
        ];
        await service.ImportAsync(user.Id, anilistAccount, anilistImport, default);
        var originalTitle = await db.MediaTitles.SingleAsync();
        var originalEntry = await db.MediaLibraryEntries.SingleAsync();
        var simklBinding = await db.MediaLibraryProviderBindings.SingleAsync(
            binding => binding.ConnectedServiceAccountId == account.Id);

        var expected = MediaProviderWriteAccount.From(account);
        var fetched = MakeImport(originalAt.AddMinutes(1), progress: 9, score: 90);
        fetched.ProviderId = provider;
        fetched.Items[0].ProviderMediaId = "anime:42";
        fetched.Items = [fetched.Items[0], new()
        {
            ProviderMediaId = "anime:43",
            Title = "Title only in account A",
            MediaKind = MediaKinds.Anime,
            Status = MediaLibraryStatuses.Current,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode,
            ProgressEpisodes = 5
        }];

        var options = (DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>();
        await using var lockDb = new ApplicationDbContext(options);
        var importLock = new MappingLockAttempt();
        await using var importDb = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(options)
            .AddInterceptors(importLock).Options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var lockPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = MediaProviderSeasonMappingService.WithWriteAsync(lockDb, async () =>
        {
            lockPid.SetResult(((NpgsqlConnection)lockDb.Database.GetDbConnection()).ProcessID);
            await release.Task.WaitAsync(token);
            return true;
        }, token);

        Task<MediaLibraryImportPersistenceResult>? importing = null;
        Exception? importException = null;
        try
        {
            var holderPid = await lockPid.Task.WaitAsync(token);
            importing = MakeService(importDb).ImportAsync(user.Id, expected, fetched, token);
            Assert.Same(importLock.Pid.Task, await Task.WhenAny(importing, importLock.Pid.Task).WaitAsync(token));
            var importPid = await importLock.Pid.Task;
            while (!importing.IsCompleted && !await db.Database.SqlQuery<bool>($"""
                SELECT {holderPid} = ANY(pg_blocking_pids({importPid})) AS "Value"
                """).SingleAsync(token))
            {
                await Task.Delay(10, token);
            }
            Assert.False(importing.IsCompleted);

            // Switch the identity on the same row and detach A's history while import is blocked.
            account.ExternalAccountId = replacementAccountId;
            simklBinding.ConnectedServiceAccountId = null;
            await db.SaveChangesAsync(token);
        }
        finally
        {
            release.TrySetResult();
            await holding;
            if (importing is { } importTask)
                importException = await Record.ExceptionAsync(() => importTask);
        }

        Assert.Equal("platform_account_changed", Assert.IsType<PlatformApiException>(importException).Code);
        Assert.Equal(replacementAccountId, await db.ConnectedServiceAccounts.Where(row => row.Id == expected.Id)
            .Select(row => row.ExternalAccountId).SingleAsync(token));
        var entry = await db.MediaLibraryEntries.AsNoTracking().SingleAsync(token);
        Assert.Equal(originalEntry.Id, entry.Id);
        Assert.Equal(4, entry.ProgressEpisodes);
        Assert.Equal(87.5m, entry.Score);
        var bindings = await db.MediaLibraryProviderBindings.AsNoTracking().ToListAsync(token);
        Assert.Equal(2, bindings.Count);
        var detached = Assert.Single(bindings, binding => binding.Id == simklBinding.Id);
        Assert.Null(detached.ConnectedServiceAccountId);
        Assert.Equal(expected.ExternalId, detached.ProviderAccountId);
        Assert.Equal(originalAt, detached.LastRemoteUpdateAt);
        Assert.Empty(await db.MediaProviderOperations.ToListAsync(token));
        Assert.Equal(originalTitle.Id, await db.MediaTitles.Select(title => title.Id).SingleAsync(token));
        Assert.Equal(2, await db.MediaProviderLinks.CountAsync(token));
    }

    [Fact]
    public async Task ImportAsync_HeldSimklItemWithOnlyEpisodeTwoLeavesLegacyBindingUntouched()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, anilistAccount) = await SeedAccountAsync(db, 209);
        var service = MakeService(db);
        var originalAt = DateTimeOffset.UtcNow.AddDays(-1);
        await service.ImportAsync(user.Id, anilistAccount, MakeImport(originalAt, progress: 0), default);
        var entry = await db.MediaLibraryEntries.SingleAsync();
        var simklAccount = new ConnectedServiceAccount
        {
            Id = 1209,
            UserId = user.Id,
            Service = "simkl",
            ExternalAccountId = "viewer-209-simkl",
            CreatedAt = originalAt.UtcDateTime,
            UpdatedAt = originalAt.UtcDateTime
        };
        var simklLink = new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = entry.MediaTitleId,
            Provider = "simkl",
            ExternalId = "anime:1883416",
            LinkSource = MediaMappingSources.Imported,
            CreatedAt = originalAt,
            UpdatedAt = originalAt
        };
        var simklBinding = new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = simklLink.Id,
            ConnectedServiceAccountId = simklAccount.Id,
            ProviderAccountId = simklAccount.ExternalAccountId,
            ProviderLibraryEntryId = "legacy-entry",
            LastSyncedAt = originalAt,
            LastRemoteUpdateAt = originalAt,
            CreatedAt = originalAt,
            UpdatedAt = originalAt
        };
        db.AddRange(simklAccount, simklLink, simklBinding);
        await db.SaveChangesAsync();

        var incoming = MakeImport(originalAt.AddHours(1), progress: 0, score: 30m, hasNonContiguousProgress: true);
        incoming.ProviderId = "simkl";
        var held = incoming.Items[0];
        held.ProviderMediaId = "anime:1883416";
        held.Status = MediaLibraryStatuses.Completed;
        held.EpisodeCount = 2;
        held.WatchedEpisodes = [new() { SeasonNumber = 1, EpisodeNumber = 2 }];
        held.CrossReferences = [new() { ProviderId = "anilist", ProviderMediaId = "154587" }];

        var result = await service.ImportAsync(user.Id, simklAccount, incoming, default);

        Assert.Equal(0, result.ImportedCount);
        var storedEntry = await db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(0, storedEntry.ProgressEpisodes);
        Assert.Equal(MediaLibraryStatuses.Current, storedEntry.Status);
        Assert.Equal(87.5m, storedEntry.Score);
        Assert.Equal(28, (await db.MediaTitles.AsNoTracking().SingleAsync()).EpisodeCount);
        var storedBinding = await db.MediaLibraryProviderBindings.AsNoTracking()
            .SingleAsync(binding => binding.Id == simklBinding.Id);
        Assert.Equal("legacy-entry", storedBinding.ProviderLibraryEntryId);
        Assert.Equal(originalAt, storedBinding.LastSyncedAt);
        Assert.Equal(originalAt, storedBinding.LastRemoteUpdateAt);
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());

        await service.ImportAsync(user.Id, anilistAccount, MakeImport(originalAt.AddHours(2), progress: 3), default);
        Assert.Equal(3, (await db.MediaLibraryEntries.AsNoTracking().SingleAsync()).ProgressEpisodes);
        Assert.Empty(await db.MediaProviderOperations.ToListAsync());
    }

    [Fact]
    public async Task ImportAsync_NewHeldSimklItemWithOnlyEpisodeTwoCreatesNoCatalogOrLibraryRows()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 210, provider: "simkl");
        var incoming = MakeImport(DateTimeOffset.UtcNow, progress: 0, hasNonContiguousProgress: true);
        incoming.ProviderId = "simkl";
        incoming.Items[0].ProviderMediaId = "anime:1771537";
        incoming.Items[0].WatchedEpisodes = [new() { SeasonNumber = 1, EpisodeNumber = 2 }];

        var result = await MakeService(db).ImportAsync(user.Id, account, incoming, default);

        Assert.Equal(0, result.ImportedCount);
        Assert.Empty(await db.MediaTitles.ToListAsync());
        Assert.Empty(await db.MediaProviderLinks.ToListAsync());
        Assert.Empty(await db.MediaLibraryEntries.ToListAsync());
        Assert.Empty(await db.MediaLibraryProviderBindings.ToListAsync());
    }

    [Fact]
    public async Task ImportAsync_PreservesNormalizedStatusWhileApplyingNewerScore()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 208);
        var service = MakeService(db);
        var now = DateTimeOffset.UtcNow;
        await service.ImportAsync(user.Id, account, MakeImport(now, 12, now, score: 80m), CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        var sourceBinding = await db.MediaLibraryProviderBindings.SingleAsync();
        entry.Status = MediaLibraryStatuses.Completed;
        sourceBinding.LastRequestedStatus = MediaLibraryStatuses.Completed;
        sourceBinding.LastAppliedStatus = MediaLibraryStatuses.Current;

        var targetAccount = new ConnectedServiceAccount
        {
            Id = 1208,
            UserId = user.Id,
            Service = "myanimelist",
            ExternalAccountId = "viewer-208-target",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        var targetLink = new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = entry.MediaTitleId,
            Provider = "myanimelist",
            ExternalId = "anime:52991",
            LinkSource = MediaMappingSources.Imported,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.AddRange(targetAccount, targetLink, new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = targetLink.Id,
            ConnectedServiceAccountId = targetAccount.Id,
            ProviderAccountId = targetAccount.ExternalAccountId,
            LastRemoteUpdateAt = now,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();

        var newer = now.AddMinutes(2);
        var import = MakeImport(newer, 12, newer, score: 90m);
        import.Items[0].Status = MediaLibraryStatuses.Current;
        await service.ImportAsync(user.Id, account, import, CancellationToken.None);

        var persistedEntry = await db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Completed, persistedEntry.Status);
        Assert.Equal(90m, persistedEntry.Score);
        var operations = await db.MediaProviderOperations.ToListAsync();
        Assert.Equal(MediaProviderOperationTypes.ImportFanOutScore, Assert.Single(operations).OperationType);
    }

    [Fact]
    public async Task ImportAsync_GenuineRemoteStatusChangeClearsNormalizationAndImportsStatus()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, account) = await SeedAccountAsync(db, 209);
        var service = MakeService(db);
        var now = DateTimeOffset.UtcNow;
        await service.ImportAsync(user.Id, account, MakeImport(now, 12, now), CancellationToken.None);

        var entry = await db.MediaLibraryEntries.SingleAsync();
        var binding = await db.MediaLibraryProviderBindings.SingleAsync();
        entry.Status = MediaLibraryStatuses.Completed;
        binding.LastRequestedStatus = MediaLibraryStatuses.Completed;
        binding.LastAppliedStatus = MediaLibraryStatuses.Current;
        await db.SaveChangesAsync();

        var newer = now.AddMinutes(2);
        var import = MakeImport(newer, 12, newer);
        import.Items[0].Status = MediaLibraryStatuses.Paused;
        await service.ImportAsync(user.Id, account, import, CancellationToken.None);

        var persistedEntry = await db.MediaLibraryEntries.AsNoTracking().SingleAsync();
        var persistedBinding = await db.MediaLibraryProviderBindings.AsNoTracking().SingleAsync();
        Assert.Equal(MediaLibraryStatuses.Paused, persistedEntry.Status);
        Assert.Null(persistedBinding.LastRequestedStatus);
        Assert.Null(persistedBinding.LastAppliedStatus);
    }

    private sealed class ImportSavePause : SaveChangesInterceptor
    {
        public TaskCompletionSource<int?> Pid { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var connection = (NpgsqlConnection)eventData.Context!.Database.GetDbConnection();
            Pid.TrySetResult(connection.State == ConnectionState.Open ? connection.ProcessID : null);
            await Resume.Task.WaitAsync(cancellationToken);
            return result;
        }
    }

    private sealed class MappingLockAttempt : DbCommandInterceptor
    {
        public TaskCompletionSource<int> Pid { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                Pid.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID);
            }

            return ValueTask.FromResult(result);
        }
    }

    private static MediaLibraryImportService MakeService(ApplicationDbContext db) =>
        new(db, new MediaLibraryEventHub(), new MediaCatalogCanonicalizationService(
            (DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>(),
            NullLogger<MediaCatalogCanonicalizationService>.Instance), NullLogger<MediaLibraryImportService>.Instance);

    private static MediaProviderLibraryImportResult MakeImport(
        DateTimeOffset importedAt,
        int progress,
        DateTimeOffset? remoteUpdatedAt = null,
        decimal? score = 87.5m,
        bool hasNonContiguousProgress = false) => new()
    {
        ProviderId = "anilist",
        ImportedAt = importedAt,
        Items =
        [
            new MediaProviderLibraryItem
            {
                ProviderMediaId = "154587",
                ProviderLibraryEntryId = "list-154587",
                Title = "Frieren",
                NativeTitle = "Sousou no Frieren",
                Synonyms = ["Frieren: Beyond Journey's End", "Sousou no Frieren"],
                MediaKind = MediaKinds.Anime,
                Format = "TV",
                PosterUrl = "https://example.test/poster.jpg",
                EpisodeCount = 28,
                ReleasedCount = 28,
                TotalKnownCount = 28,
                Status = MediaLibraryStatuses.Current,
                Score = score,
                ProviderListNames = ["Favorites"],
                ProgressEpisodes = progress,
                HasNonContiguousProgress = hasNonContiguousProgress,
                PrimaryProgressDimension = MediaProgressDimensions.Episode,
                ReleaseStatusDimension = MediaProgressDimensions.Episode,
                LastRemoteUpdateAt = remoteUpdatedAt ?? importedAt
            }
        ]
    };

    private static async Task<(User User, ConnectedServiceAccount Account)> SeedAccountAsync(
        ApplicationDbContext db,
        int userId,
        string provider = "anilist")
    {
        var user = TestUserFactory.Create(userId, $"import-{userId}@example.test");
        var account = new ConnectedServiceAccount
        {
            Id = 800 + userId,
            UserId = user.Id,
            Service = provider,
            ExternalAccountId = $"viewer-{userId}",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.AddRange(user, account);
        await db.SaveChangesAsync();
        return (user, account);
    }

    private static async Task<(ApplicationDbContext Db, SqliteConnection Connection)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }
}
