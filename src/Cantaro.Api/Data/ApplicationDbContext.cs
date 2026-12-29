using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Npgsql;

namespace Cantaro.Api.Data;

public class ApplicationDbContext : IdentityDbContext<User, IdentityRole<int>, int>, IDataProtectionKeyContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
        ArtistReconciliationRetry = new(this);
    }

    internal ArtistReconciliationRetryState ArtistReconciliationRetry { get; }

    public DbSet<ConnectedServiceAccount> ConnectedServiceAccounts => Set<ConnectedServiceAccount>();
    public DbSet<Song> Songs => Set<Song>();
    public DbSet<SongTrack> SongTracks => Set<SongTrack>();
    public DbSet<SongCredit> SongCredits => Set<SongCredit>();
    public DbSet<SongGroupingSuggestion> SongGroupingSuggestions => Set<SongGroupingSuggestion>();
    public DbSet<Track> Tracks => Set<Track>();
    public DbSet<ProviderCatalogItem> ProviderCatalogItems => Set<ProviderCatalogItem>();
    public DbSet<TrackRelation> TrackRelations => Set<TrackRelation>();
    public DbSet<Artist> Artists => Set<Artist>();
    public DbSet<TrackArtistCredit> TrackArtistCredits => Set<TrackArtistCredit>();
    public DbSet<TrackObservation> TrackObservations => Set<TrackObservation>();
    public DbSet<TrackMatchQueueItem> TrackMatchQueueItems => Set<TrackMatchQueueItem>();
    public DbSet<TrackResolutionCandidate> TrackResolutionCandidates => Set<TrackResolutionCandidate>();
    public DbSet<PlaylistArtwork> PlaylistArtworks => Set<PlaylistArtwork>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistEntry> PlaylistEntries => Set<PlaylistEntry>();
    public DbSet<ServicePlaylistMapping> ServicePlaylistMappings => Set<ServicePlaylistMapping>();
    public DbSet<PlaylistSourceSnapshot> PlaylistSourceSnapshots => Set<PlaylistSourceSnapshot>();
    public DbSet<PlaylistSourceOccurrence> PlaylistSourceOccurrences => Set<PlaylistSourceOccurrence>();
    public DbSet<PlaylistRecordingDecision> PlaylistRecordingDecisions => Set<PlaylistRecordingDecision>();
    public DbSet<PlaylistExportAttempt> PlaylistExportAttempts => Set<PlaylistExportAttempt>();
    public DbSet<SpotifyApiGateState> SpotifyApiGateStates => Set<SpotifyApiGateState>();
    public DbSet<SpotifySearchCacheEntry> SpotifySearchCacheEntries => Set<SpotifySearchCacheEntry>();
    public DbSet<MusicSyncJob> MusicSyncJobs => Set<MusicSyncJob>();
    public DbSet<MediaTitle> MediaTitles => Set<MediaTitle>();
    public DbSet<MediaTitleAlias> MediaTitleAliases => Set<MediaTitleAlias>();
    public DbSet<MediaTitleAliasWord> MediaTitleAliasWords => Set<MediaTitleAliasWord>();
    public DbSet<MediaTitleRelation> MediaTitleRelations => Set<MediaTitleRelation>();
    public DbSet<MediaProviderSeasonMapping> MediaProviderSeasonMappings => Set<MediaProviderSeasonMapping>();
    public DbSet<MediaProviderLink> MediaProviderLinks => Set<MediaProviderLink>();
    public DbSet<MediaEpisode> MediaEpisodes => Set<MediaEpisode>();
    public DbSet<MediaEpisodeProviderContent> MediaEpisodeProviderContents => Set<MediaEpisodeProviderContent>();
    public DbSet<MediaProviderEpisode> MediaProviderEpisodes => Set<MediaProviderEpisode>();
    public DbSet<MediaProviderEpisodeMapping> MediaProviderEpisodeMappings => Set<MediaProviderEpisodeMapping>();
    public DbSet<MediaLibraryEntry> MediaLibraryEntries => Set<MediaLibraryEntry>();
    internal DbSet<AioStreamsExternalCompletion> AioStreamsExternalCompletions => Set<AioStreamsExternalCompletion>();
    internal DbSet<AioStreamsWatchEvent> AioStreamsWatchEvents => Set<AioStreamsWatchEvent>();
    public DbSet<MediaLibraryProviderBinding> MediaLibraryProviderBindings => Set<MediaLibraryProviderBinding>();
    public DbSet<MediaProviderLibrarySnapshot> MediaProviderLibrarySnapshots => Set<MediaProviderLibrarySnapshot>();
    public DbSet<MediaProviderListMembership> MediaProviderListMemberships => Set<MediaProviderListMembership>();
    public DbSet<MediaProviderOperation> MediaProviderOperations => Set<MediaProviderOperation>();
    public DbSet<MediaObservation> MediaObservations => Set<MediaObservation>();
    public DbSet<MediaObservationCandidate> MediaObservationCandidates => Set<MediaObservationCandidate>();
    public DbSet<ExtensionAuthorizationCode> ExtensionAuthorizationCodes => Set<ExtensionAuthorizationCode>();
    public DbSet<ExtensionRefreshToken> ExtensionRefreshTokens => Set<ExtensionRefreshToken>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<ArtistProviderLink> ArtistProviderLinks => Set<ArtistProviderLink>();
    public DbSet<ArtistReconciliationConflict> ArtistReconciliationConflicts => Set<ArtistReconciliationConflict>();
    public DbSet<UserSettings> UserSettings => Set<UserSettings>();

    public override int SaveChanges() => SaveChanges(true);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        try
        {
            PrepareChanges();
            var changedTitles = GetTitlesWithAliasChanges();
            DetachTrackedTitleAliasProjections(changedTitles);
            var existingTitleIds = GetExistingTitleIds(changedTitles);
            if (existingTitleIds.Length > 0)
            {
                MediaTitleAliases.AsTracking().Where(alias => existingTitleIds.Contains(alias.MediaTitleId)).Load();
                MediaTitleAliasWords.AsTracking().Where(word => existingTitleIds.Contains(word.MediaTitleId)).Load();
            }
            UpdateTitleAliases(changedTitles);
            return base.SaveChanges(acceptAllChangesOnSuccess);
        }
        catch (DbUpdateException exception) when (IsAliasWordConcurrencyConflict(exception))
        {
            throw new DbUpdateConcurrencyException("A concurrent update changed the media title word index.", exception);
        }
        finally
        {
            ArtistReconciliationRetry.Clear();
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
        SaveChangesAsync(true, cancellationToken);

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                PrepareChanges();
                var changedTitles = GetTitlesWithAliasChanges();
                DetachTrackedTitleAliasProjections(changedTitles);
                var existingTitleIds = GetExistingTitleIds(changedTitles);
                if (existingTitleIds.Length > 0)
                {
                    await MediaTitleAliases.AsTracking().Where(alias => existingTitleIds.Contains(alias.MediaTitleId))
                        .LoadAsync(cancellationToken);
                    await MediaTitleAliasWords.AsTracking().Where(word => existingTitleIds.Contains(word.MediaTitleId))
                        .LoadAsync(cancellationToken);
                }
                UpdateTitleAliases(changedTitles);
                try
                {
                    return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                }
                catch (DbUpdateException exception) when (attempt < 2 && ArtistReconciliationRetry.CanRetry(exception))
                {
                    await ArtistReconciliationRetry.ReplayAsync(cancellationToken);
                }
                catch (DbUpdateException exception) when (IsAliasWordConcurrencyConflict(exception))
                {
                    throw new DbUpdateConcurrencyException("A concurrent update changed the media title word index.", exception);
                }
            }
        }
        finally
        {
            ArtistReconciliationRetry.Clear();
        }
    }

    private static bool IsAliasWordConcurrencyConflict(DbUpdateException exception) => exception.InnerException is PostgresException
    {
        SqlState: PostgresErrorCodes.UniqueViolation,
        ConstraintName: "PK_MediaTitleAliasWords"
    };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ProviderCatalogItem>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.HasAlternateKey(item => new { item.Id, item.SourceType, item.ExternalId });
            entity.HasIndex(item => new { item.SourceType, item.ExternalId }).IsUnique();
            entity.HasIndex(item => new { item.NormalizedTitle, item.NormalizedArtist });
            entity.HasIndex(item => item.NormalizedIsrc);
            entity.HasIndex(item => item.NormalizedMusicBrainzRecordingId);
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.Property(item => item.AssociationRevision).IsConcurrencyToken();
            entity.Property(item => item.PresentationKind).HasConversion<short>();
            entity.HasOne(item => item.Track).WithMany(track => track.ProviderItems)
                .HasForeignKey(item => item.TrackId).OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("CK_ProviderCatalogItems_PresentationConfidence",
                    "\"PresentationConfidence\" IS NULL OR (\"PresentationConfidence\" >= 0 AND \"PresentationConfidence\" <= 100)");
                table.HasCheckConstraint("CK_ProviderCatalogItems_VerifiedAssociation",
                    "\"AssociationState\" <> 1 OR (\"TrackId\" IS NOT NULL AND \"AssociationMethod\" IS NOT NULL AND \"AssociationMethod\" IN ('provider_origin', 'independent_recording') AND \"AssociationVerifiedAt\" IS NOT NULL AND \"AssociationEvidenceJson\" IS NOT NULL AND \"AssociationFactsRevision\" IS NOT NULL AND \"AssociationFactsRevision\" > 0)");
            });
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                entity.Property(item => item.VerifiedAt).HasConversion(
                    value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
                entity.Property(item => item.RevalidateAfter).HasConversion(
                    value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
            }
        });
        modelBuilder.Entity<TrackArtistCredit>().HasOne(item => item.ProviderCatalogItem).WithMany()
            .HasForeignKey(item => item.ProviderCatalogItemId).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<TrackObservation>().HasOne(item => item.ProviderCatalogItem).WithMany()
            .HasForeignKey(item => new { item.ProviderCatalogItemId, item.SourceType, item.ExternalId })
            .HasPrincipalKey(item => new { item.Id, item.SourceType, item.ExternalId }).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<TrackObservation>().HasOne<User>().WithMany()
            .HasForeignKey(item => item.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<User>(entity =>
        {
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<UserSettings>(entity =>
        {
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.DisplayName).HasMaxLength(100);
            entity.Property(e => e.Theme).HasMaxLength(16);
            entity.Property(e => e.PreferredMediaReleaseTrack)
                .HasDefaultValue(MediaReleaseTrackPreferences.Default);
            entity.Property(e => e.DisabledWatchProviders)
                .HasDefaultValue(Array.Empty<string>());
            entity.Property(e => e.AvatarObjectKey).HasMaxLength(512);
            entity.Property(e => e.AvatarETag).HasMaxLength(128);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.User)
                .WithOne(u => u.Settings)
                .HasForeignKey<UserSettings>(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ConnectedServiceAccount>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.UserId, e.Service });

            entity.HasIndex(e => new { e.UserId, e.Service })
                .IsUnique();

            entity.HasIndex(e => e.ExternalAccountId);

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.ConnectionState).HasMaxLength(32).HasDefaultValue("connected");
            entity.Property(e => e.ReconnectReason).HasMaxLength(128);
            entity.HasIndex(e => e.TokenRefreshLeaseExpiresAt);

            entity.HasOne(e => e.User)
                .WithMany(u => u.ConnectedServiceAccounts)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExtensionRefreshToken>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => e.TokenHash)
                .IsUnique();

            entity.HasIndex(e => new { e.UserId, e.ClientId });
            entity.HasIndex(e => e.ExpiresAt);

            entity.Property(e => e.ClientId)
                .HasMaxLength(200);

            entity.Property(e => e.TokenHash)
                .HasMaxLength(256);

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ExtensionAuthorizationCode>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => e.CodeHash)
                .IsUnique();

            entity.HasIndex(e => e.ExpiresAt);

            entity.Property(e => e.ClientId)
                .HasMaxLength(200);

            entity.Property(e => e.RedirectUri)
                .HasMaxLength(2048);

            entity.Property(e => e.CodeChallenge)
                .HasMaxLength(256);

            entity.Property(e => e.CodeHash)
                .HasMaxLength(256);

            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Song>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
        });

        modelBuilder.Entity<SongTrack>(entity =>
        {
            entity.HasKey(e => new { e.SongId, e.TrackId });
            entity.HasIndex(e => new { e.TrackId, e.SongId });

            entity.HasOne(e => e.Song)
                .WithMany(song => song.TrackMemberships)
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Track)
                .WithMany(track => track.SongMemberships)
                .HasForeignKey(e => e.TrackId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SongGroupingSuggestion>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).HasMaxLength(32);
            entity.Property(e => e.Status).HasMaxLength(16);
            entity.Property(e => e.Confidence).HasPrecision(5, 4);
            entity.Property(e => e.EvidenceJson).HasColumnType("jsonb");
            entity.HasIndex(e => new { e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.CandidateTrackId, e.TargetSongId })
                .IsUnique();

            entity.HasOne(e => e.CandidateTrack)
                .WithMany()
                .HasForeignKey(e => e.CandidateTrackId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.AnchorTrack)
                .WithMany()
                .HasForeignKey(e => e.AnchorTrackId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.SourceSong)
                .WithMany()
                .HasForeignKey(e => e.SourceSongId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.TargetSong)
                .WithMany()
                .HasForeignKey(e => e.TargetSongId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ReviewedByUser)
                .WithMany()
                .HasForeignKey(e => e.ReviewedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Track>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.VersionFlags).HasConversion<long>();
            entity.Property(e => e.VersionEvidence).HasColumnType("jsonb");

            entity.HasIndex(e => e.MbidRecording);
            entity.HasIndex(e => e.Isrc);
        });

        modelBuilder.Entity<Artist>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne<Artist>().WithMany().HasForeignKey(e => e.MergedIntoArtistId)
                .OnDelete(DeleteBehavior.Restrict);

            // Provider links identify artists. Names are intentionally nonunique.
        });

        modelBuilder.Entity<ArtistProviderLink>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Provider).HasMaxLength(50);
            entity.Property(e => e.ExternalId).HasMaxLength(200);
            entity.HasIndex(e => new { e.Provider, e.ExternalId }).IsUnique();
            entity.HasIndex(e => new { e.ArtistId, e.Provider }).IsUnique();
            entity.HasOne(e => e.Artist).WithMany(e => e.ProviderLinks)
                .HasForeignKey(e => e.ArtistId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ArtistReconciliationConflict>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EvidenceKey).HasMaxLength(64);
            entity.HasIndex(e => new { e.TrackId, e.EvidenceKey }).IsUnique();
            entity.HasOne(e => e.Track).WithMany().HasForeignKey(e => e.TrackId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.ProviderCatalogItem).WithMany().HasForeignKey(e => e.ProviderCatalogItemId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TrackArtistCredit>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Role).HasConversion<short>();

            entity.HasIndex(e => new { e.TrackId, e.Position }).IsUnique();
            entity.HasIndex(e => new { e.TrackId, e.ArtistId, e.Role }).IsUnique();

            entity.HasOne(e => e.Track)
                .WithMany(t => t.ArtistCredits)
                .HasForeignKey(e => e.TrackId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Artist)
                .WithMany(a => a.TrackCredits)
                .HasForeignKey(e => e.ArtistId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SongCredit>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Role).HasConversion<short>();

            entity.HasIndex(e => new { e.SongId, e.Position }).IsUnique();
            entity.HasIndex(e => new { e.SongId, e.ArtistId, e.Role }).IsUnique();

            entity.HasOne(e => e.Song)
                .WithMany(song => song.Credits)
                .HasForeignKey(e => e.SongId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Artist)
                .WithMany(artist => artist.SongCredits)
                .HasForeignKey(e => e.ArtistId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TrackRelation>(entity =>
        {
            entity.HasKey(e => new { e.FromTrackId, e.ToTrackId, e.RelationType });
            entity.Property(e => e.RelationType).HasConversion<short>();
            entity.HasIndex(e => new { e.ToTrackId, e.RelationType, e.FromTrackId });
            entity.ToTable(table => table.HasCheckConstraint(
                "CK_TrackRelations_NoSelfRelation",
                "\"FromTrackId\" <> \"ToTrackId\""));

            entity.HasOne(e => e.FromTrack)
                .WithMany(track => track.OutgoingRelations)
                .HasForeignKey(e => e.FromTrackId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ToTrack)
                .WithMany(track => track.IncomingRelations)
                .HasForeignKey(e => e.ToTrackId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrackObservation>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.OwnerUserId });

            entity.HasIndex(e => new { e.OwnerUserId, e.SourceType, e.ExternalId })
                .IsUnique();

            entity.HasIndex(e => e.MatchStatus);
            entity.HasIndex(e => new { e.OwnerUserId, e.TrackId });
            entity.HasIndex(e => e.ProviderCatalogItemId);
            entity.ToTable(table => table.HasCheckConstraint("CK_TrackObservations_Input",
                "(\"InputKind\" = 2 AND \"Title\" IS NOT NULL AND length(trim(\"Title\")) > 0) OR (\"InputKind\" IN (0, 1) AND (\"InputKind\" <> 1 OR \"ProviderCatalogItemId\" IS NOT NULL) AND \"Title\" IS NULL AND \"Artist\" IS NULL AND \"ThumbnailUrl\" IS NULL AND \"DurationSeconds\" IS NULL AND \"PrivateInputJson\" IS NULL)"));

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.Track)
                .WithMany()
                .HasForeignKey(e => e.TrackId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.Property(e => e.MatchStatus).IsConcurrencyToken();

            entity.HasMany(e => e.Candidates)
                .WithOne(c => c.TrackObservation)
                .HasForeignKey(c => c.TrackObservationId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<TrackResolutionCandidate>().WithMany()
                .HasForeignKey(e => new { e.AcceptedCandidateId, e.Id })
                .HasPrincipalKey(e => new { e.Id, e.TrackObservationId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<TrackMatchQueueItem>(entity =>
        {
            entity.HasKey(item => item.TrackObservationId);
            entity.HasIndex(item => item.NextAttemptAt);
            entity.HasOne(item => item.TrackObservation)
                .WithOne(observation => observation.MatchQueueItem)
                .HasForeignKey<TrackMatchQueueItem>(item => item.TrackObservationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrackResolutionCandidate>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.AnchorTrack).WithMany().HasForeignKey(e => e.AnchorTrackId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(e => e.AnchorTrackId);
            entity.HasAlternateKey(e => new { e.Id, e.TrackObservationId });
            entity.HasOne(e => e.ProviderCatalogItem).WithMany()
                .HasForeignKey(e => new { e.ProviderCatalogItemId, e.CandidateSource, e.ExternalId })
                .HasPrincipalKey(e => new { e.Id, e.SourceType, e.ExternalId }).OnDelete(DeleteBehavior.Restrict);
            entity.ToTable(table => table.HasCheckConstraint("CK_TrackResolutionCandidates_PublicInput",
                "\"ProviderCatalogItemId\" IS NULL OR (\"ProviderCatalogRevision\" IS NOT NULL AND \"ProviderCatalogRevision\" > 0 AND \"Title\" IS NULL AND \"Artist\" IS NULL AND \"MbidRecording\" IS NULL AND \"Isrc\" IS NULL AND \"DurationSeconds\" IS NULL)"));

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasIndex(e => new { e.TrackObservationId, e.Score });
        });

        modelBuilder.Entity<Playlist>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasAlternateKey(e => new { e.Id, e.UserId });

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.ImportedFromService).HasMaxLength(64);
            entity.HasIndex(e => e.NextSyncAt);
            entity.Property(e => e.SyncRevision).IsConcurrencyToken();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaylistArtwork>(entity =>
        {
            entity.HasKey(e => e.PlaylistId);
            entity.HasOne<Playlist>().WithMany()
                .HasForeignKey(e => new { e.PlaylistId, e.UserId })
                .HasPrincipalKey(e => new { e.Id, e.UserId })
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaylistEntry>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Unique index on (PlaylistId, Position)
            entity.HasIndex(e => new { e.PlaylistId, e.Position })
                .IsUnique();
            entity.HasIndex(e => new { e.PlaylistId, e.TrackId })
                .HasFilter("\"TrackId\" IS NOT NULL");

            entity.HasOne(e => e.Playlist)
                .WithMany(p => p.Entries)
                .HasForeignKey(e => new { e.PlaylistId, e.OwnerUserId })
                .HasPrincipalKey(e => new { e.Id, e.UserId })
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Track)
                .WithMany(t => t.PlaylistEntries)
                .HasForeignKey(e => e.TrackId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.TrackObservation)
                .WithMany(o => o.PlaylistEntries)
                .HasForeignKey(e => new { e.TrackObservationId, e.OwnerUserId })
                .HasPrincipalKey(e => new { e.Id, e.OwnerUserId })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ServicePlaylistMapping>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Service, e.ExternalAccountId, e.ServicePlaylistId })
                .IsUnique().HasFilter("\"State\" <> 'unlinked'");
            entity.HasIndex(e => new { e.PlaylistId, e.Service, e.ExternalAccountId })
                .IsUnique().HasFilter("\"State\" <> 'unlinked'");
            entity.HasIndex(e => e.NextAttemptAt);

            entity.HasOne(e => e.Playlist)
                .WithMany(p => p.ServiceMappings)
                .HasForeignKey(e => new { e.PlaylistId, e.UserId })
                .HasPrincipalKey(e => new { e.Id, e.UserId })
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ConnectedServiceAccount)
                .WithMany(a => a.ServicePlaylistMappings)
                .HasForeignKey(e => new { e.ConnectedServiceAccountId, e.UserId, e.Service })
                .HasPrincipalKey(e => new { e.Id, e.UserId, e.Service })
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PlaylistSourceSnapshot>(entity =>
        {
            entity.HasKey(item => item.MappingId);
            entity.Property(item => item.Generation).IsConcurrencyToken();
            entity.HasOne<ServicePlaylistMapping>().WithOne()
                .HasForeignKey<PlaylistSourceSnapshot>(item => item.MappingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.Property(item => item.CompletedAt)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
        });

        modelBuilder.Entity<PlaylistRecordingDecision>(entity =>
        {
            entity.HasKey(item => new { item.MappingId, item.EntryId });
            entity.Property(item => item.EvidenceFingerprint).HasMaxLength(64);
            entity.Property(item => item.Version).IsConcurrencyToken();
            entity.HasOne<PlaylistSourceSnapshot>().WithMany()
                .HasForeignKey(item => item.MappingId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PlaylistEntry>().WithMany()
                .HasForeignKey(item => item.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaylistSourceOccurrence>(entity =>
        {
            entity.HasKey(item => new { item.MappingId, item.Position });
            entity.HasQueryFilter(item => !item.ReceiptOnly);
            entity.Property(item => item.ReceiptOnly).IsConcurrencyToken();
            entity.HasOne<ServicePlaylistMapping>().WithMany()
                .HasForeignKey(item => item.MappingId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PlaylistEntry>().WithMany()
                .HasForeignKey(item => item.EntryId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PlaylistExportAttempt>(entity =>
        {
            entity.HasKey(item => new { item.UserId, item.Service, item.ExternalAccountId,
                item.ServicePlaylistId, item.ExternalTrackId });
            // Local playlist, entry, recording and connected-account deletion
            // must not erase read suppression. Deleting the user can erase it.
            entity.HasOne<User>().WithMany().HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SpotifySearchCacheEntry>(entity =>
        {
            entity.HasKey(item => item.Key);
            entity.Property(item => item.Key).HasMaxLength(64);
            entity.HasIndex(item => item.ExpiresAt);
        });

        modelBuilder.Entity<SpotifyApiGateState>(entity =>
        {
            entity.HasKey(e => e.Id);
            // Store times as UTC ticks so deadline comparisons remain translatable
            // by SQLite as well as PostgreSQL.
            entity.Property(e => e.NotBefore)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            entity.Property(e => e.NextRequestAt)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            entity.Property(e => e.NormalLastRateLimitAt)
                .HasConversion(value => value.HasValue ? value.Value.UtcTicks : (long?)null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
            entity.Property(e => e.QuotaLastRateLimitAt)
                .HasConversion(value => value.HasValue ? value.Value.UtcTicks : (long?)null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
            entity.Property(e => e.UpdatedAt)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
            entity.Property(e => e.Version).IsConcurrencyToken();
            entity.HasData(new SpotifyApiGateState
            {
                Id = 1,
                NotBefore = DateTimeOffset.MinValue,
                NextRequestAt = DateTimeOffset.MinValue,
                UpdatedAt = DateTimeOffset.MinValue,
                Version = 0
            });
        });

        modelBuilder.Entity<MusicSyncJob>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.UserId, e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.UserId, e.CreatedAt, e.Id });
            entity.HasIndex(e => e.ConnectedServiceAccountId);
            entity.HasIndex(e => new { e.UserId, e.Service })
                .IsUnique()
                .HasFilter("\"Status\" IN ('queued', 'running')");
            entity.Property(e => e.Service).HasMaxLength(64);
            entity.Property(e => e.Status).HasMaxLength(32);
            entity.Property(e => e.CurrentSongName).HasMaxLength(512);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.ConnectedServiceAccount)
                .WithMany()
                .HasForeignKey(e => e.ConnectedServiceAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<MediaTitle>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Format).HasMaxLength(32);

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasIndex(e => new { e.MediaKind, e.CanonicalTitle });

            // A stale title update must not commit aliases for another title version.
            entity.Property(e => e.CanonicalTitle).IsConcurrencyToken();
            entity.Property(e => e.OriginalTitle).IsConcurrencyToken();
            entity.Property(e => e.Synonyms).IsConcurrencyToken();
        });

        modelBuilder.Entity<MediaTitleAlias>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.NormalizedKey).HasMaxLength(64);
            entity.Property(e => e.SeasonFamilyKey).HasMaxLength(64);
            entity.HasIndex(e => e.NormalizedKey);
            entity.HasIndex(e => e.SeasonFamilyKey);
            entity.HasOne(e => e.MediaTitle)
                .WithMany()
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Cascade);

            if (Database.IsNpgsql())
            {
                entity.Property(e => e.NormalizedTitle).UseCollation("C");
                entity.Property(e => e.SeasonFamily).UseCollation("C");
            }
        });

        modelBuilder.Entity<MediaTitleAliasWord>(entity =>
        {
            entity.HasKey(e => new { e.WordKey, e.MediaTitleId });
            entity.Property(e => e.WordKey).HasMaxLength(64);
            entity.HasOne<MediaTitle>()
                .WithMany()
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaTitleRelation>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.RelationType).HasMaxLength(32);
            entity.Property(e => e.SourceProvider).HasMaxLength(64);
            entity.Property(e => e.SourceRelationId).HasMaxLength(256);

            entity.HasIndex(e => new
                {
                    e.MediaTitleId,
                    e.RelatedMediaTitleId,
                    e.RelationType,
                    e.SourceProvider
                })
                .IsUnique();

            entity.HasIndex(e => new
            {
                e.RelatedMediaTitleId,
                e.RelationType,
                e.MediaTitleId
            });

            entity.ToTable(table => table.HasCheckConstraint(
                "CK_MediaTitleRelations_NoSelfRelation",
                "\"MediaTitleId\" <> \"RelatedMediaTitleId\""));

            entity.HasOne(e => e.MediaTitle)
                .WithMany(title => title.OutgoingRelations)
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.RelatedMediaTitle)
                .WithMany(title => title.IncomingRelations)
                .HasForeignKey(e => e.RelatedMediaTitleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MediaProviderLink>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.MediaTitleId, e.Provider })
                .IsUnique();

            entity.HasIndex(e => new { e.Provider, e.ExternalId })
                .IsUnique();

            entity.Property(e => e.SpecialEpisodeCatalogSnapshot).HasColumnType("jsonb");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.MediaTitle)
                .WithMany(t => t.ProviderLinks)
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.LinkedByUser)
                .WithMany()
                .HasForeignKey(e => e.LinkedByUserId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<MediaProviderSeasonMapping>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Provider).HasMaxLength(64);
            entity.Property(e => e.ProviderSeriesId).HasMaxLength(256);
            entity.Property(e => e.ProviderSeasonId).HasMaxLength(256);
            entity.Property(e => e.MappingSource).HasMaxLength(64);
            entity.Property(e => e.Confidence).HasPrecision(5, 4);
            entity.Property(e => e.LastObservedAt).HasPrecision(6);

            entity.Property(e => e.ProviderSeasonKey).HasMaxLength(264);
            entity.Property(e => e.NormalizedSeasonTitle).HasMaxLength(512);
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId, e.ProviderSeasonKey, e.ProviderEpisodeStart, e.ProviderEpisodeEnd })
                .IsUnique();
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId, e.ProviderSeasonKey, e.ProviderEpisodeStart })
                .IsUnique().HasFilter("\"ProviderEpisodeEnd\" IS NULL");
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId, e.ProviderSeasonKey, e.ProviderEpisodeEnd })
                .IsUnique().HasFilter("\"ProviderEpisodeStart\" IS NULL");
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId, e.ProviderSeasonKey })
                .IsUnique().HasFilter("\"ProviderEpisodeStart\" IS NULL AND \"ProviderEpisodeEnd\" IS NULL");
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId, e.ProviderSeasonNumber });
            entity.HasIndex(e => e.MediaTitleId);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("CK_MediaProviderSeasonMappings_Source",
                    "\"MappingSource\" IN ('automatic', 'manual')");
                table.HasCheckConstraint("CK_MediaProviderSeasonMappings_Range",
                    "COALESCE(\"ProviderEpisodeStart\", 1) >= 1 AND COALESCE(\"ProviderEpisodeEnd\", 2147483647) >= COALESCE(\"ProviderEpisodeStart\", 1)");
            });

            entity.HasOne(e => e.MediaTitle)
                .WithMany(title => title.ProviderSeasonMappings)
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaEpisode>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.MediaTitleId, e.EpisodeNumber })
                .IsUnique();

            entity.Property(e => e.Title).HasMaxLength(512);
            entity.Property(e => e.AvailableSubtitleLanguageCodes).HasDefaultValue(Array.Empty<string>());
            entity.Property(e => e.AvailableAudioLanguageCodes).HasDefaultValue(Array.Empty<string>());
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.ToTable(table => table.HasCheckConstraint(
                "CK_MediaEpisodes_EpisodeNumber",
                "\"EpisodeNumber\" > 0"));

            entity.HasOne(e => e.MediaTitle)
                .WithMany(t => t.Episodes)
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaEpisodeProviderContent>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.MediaEpisodeId, e.Provider, e.ProviderContentKey })
                .IsUnique();
            entity.HasIndex(e => new { e.Provider, e.ProviderContentKey });

            entity.Property(e => e.Provider).HasMaxLength(64);
            entity.Property(e => e.ProviderContentKey).HasMaxLength(256);
            entity.Property(e => e.ProviderSeriesId).HasMaxLength(256);
            entity.Property(e => e.ProviderSeasonId).HasMaxLength(256);

            entity.HasOne(e => e.MediaEpisode)
                .WithMany(e => e.ProviderContents)
                .HasForeignKey(e => e.MediaEpisodeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaProviderEpisode>(entity =>
        {
            entity.HasKey(e => new { e.Provider, e.ProviderEpisodeId });
            entity.HasIndex(e => new { e.Provider, e.ContentKey });
            entity.HasIndex(e => new { e.Provider, e.ProviderSeriesId });
            entity.Property(e => e.Provider).HasMaxLength(64);
            entity.Property(e => e.ProviderEpisodeId).HasMaxLength(256);
            entity.Property(e => e.ProviderSeriesId).HasMaxLength(256);
            entity.Property(e => e.ProviderSeasonId).HasMaxLength(256);
            entity.Property(e => e.NormalizedSeasonTitle).HasMaxLength(512);
            entity.Property(e => e.ContentKey).HasMaxLength(256);
            entity.Property(e => e.AudioLocale).HasMaxLength(35);
            entity.Property(e => e.ReleaseTrack).HasMaxLength(64);
            entity.Property(e => e.EpisodeTitle).HasMaxLength(512);
            entity.Property(e => e.ProviderUrlPath).HasMaxLength(1024);
            entity.ToTable(table => table.HasCheckConstraint("CK_MediaProviderEpisodes_SeenCount", "\"SeenCount\" > 0"));
        });

        modelBuilder.Entity<MediaProviderEpisodeMapping>(entity =>
        {
            entity.HasKey(e => new { e.Provider, e.ProviderEpisodeId });
            entity.Property(e => e.Provider).HasMaxLength(64);
            entity.Property(e => e.ProviderEpisodeId).HasMaxLength(256);
            entity.Property(e => e.MappingSource).HasMaxLength(64);
            entity.Property(e => e.LastObservedAt).HasPrecision(6);
            entity.HasOne(e => e.MediaTitle).WithMany().HasForeignKey(e => e.MediaTitleId);
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("CK_MediaProviderEpisodeMappings_Source",
                    "\"MappingSource\" IN ('automatic', 'manual')");
                table.HasCheckConstraint("CK_MediaProviderEpisodeMappings_Number", "\"CanonicalEpisodeNumber\" > 0");
            });
        });

        modelBuilder.Entity<MediaLibraryEntry>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.UserId, e.MediaTitleId })
                .IsUnique();

            entity.HasIndex(e => new { e.UserId, e.Status });
            entity.HasIndex(e => new { e.UserId, e.UpdatedAt, e.Id });

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.AioStreamsProgressResetAt).ValueGeneratedOnAddOrUpdate();
            entity.Property(e => e.Score).HasPrecision(5, 2);
            entity.ToTable(table => table.HasCheckConstraint(
                "CK_MediaLibraryEntries_Score",
                "\"Score\" IS NULL OR (CAST(\"Score\" AS NUMERIC) >= 1 AND CAST(\"Score\" AS NUMERIC) <= 100)"));

            entity.HasOne(e => e.User)
                .WithMany(u => u.MediaLibraryEntries)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.MediaTitle)
                .WithMany(t => t.LibraryEntries)
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AioStreamsExternalCompletion>(entity =>
        {
            entity.ToTable("AioStreamsExternalCompletions");
            entity.HasIndex(e => e.MediaLibraryEntryId);
            entity.HasOne<MediaLibraryEntry>().WithMany().HasForeignKey(e => e.MediaLibraryEntryId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AioStreamsPairing>(entity =>
        {
            entity.ToTable("AioStreamsPairings");
            entity.HasKey(e => e.UserId);
            entity.Property(e => e.TokenHash).HasMaxLength(43);
            entity.Property(e => e.PlaybackInstanceUrl).HasMaxLength(2048);
            entity.Property(e => e.SyncLibraryWatchState).HasDefaultValue(false);
            entity.HasIndex(e => e.TokenHash).IsUnique();
            entity.HasOne<User>().WithMany().HasForeignKey(e => e.UserId);
        });

        modelBuilder.Entity<AioStreamsWatchEvent>(entity =>
        {
            entity.ToTable("AioStreamsWatchEvents");
            entity.Property(e => e.EventId).HasMaxLength(512);
            entity.Property(e => e.Type).HasMaxLength(16);
            entity.Property(e => e.MetaId).HasMaxLength(256);
            entity.Property(e => e.VideoId).HasMaxLength(64);
            entity.HasIndex(e => new { e.UserId, e.EventId }).IsUnique();
            entity.HasIndex(e => new { e.MediaLibraryEntryId, e.MediaEpisodeId, e.EventId }).IsUnique();
            entity.HasIndex(e => new { e.MediaLibraryEntryId, e.MediaEpisodeId, e.At, e.Id });
            entity.HasOne<MediaLibraryEntry>().WithMany().HasForeignKey(e => e.MediaLibraryEntryId);
            entity.HasOne<MediaEpisode>().WithMany().HasForeignKey(e => e.MediaEpisodeId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaProviderLibrarySnapshot>(entity =>
        {
            entity.HasKey(e => e.ConnectedServiceAccountId);
            entity.Property(e => e.ItemsJson).IsRequired();
            entity.HasOne(e => e.ConnectedServiceAccount)
                .WithOne()
                .HasForeignKey<MediaProviderLibrarySnapshot>(e => e.ConnectedServiceAccountId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaLibraryProviderBinding>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new
                {
                    e.MediaLibraryEntryId,
                    e.MediaProviderLinkId,
                    e.ProviderAccountId
                })
                .IsUnique();

            entity.HasIndex(e => e.ConnectedServiceAccountId);
            entity.Property(e => e.ProviderAccountId).HasMaxLength(256);
            entity.Property(e => e.ProviderLibraryEntryId).HasMaxLength(256);
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.MediaLibraryEntry)
                .WithMany(entry => entry.ProviderBindings)
                .HasForeignKey(e => e.MediaLibraryEntryId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.MediaProviderLink)
                .WithMany(link => link.LibraryBindings)
                .HasForeignKey(e => e.MediaProviderLinkId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ConnectedServiceAccount)
                .WithMany(a => a.MediaLibraryProviderBindings)
                .HasForeignKey(e => e.ConnectedServiceAccountId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<MediaProviderListMembership>(entity =>
        {
            entity.HasKey(e => new { e.MediaLibraryProviderBindingId, e.Name });
            entity.HasIndex(e => new { e.Name, e.MediaLibraryProviderBindingId });
            entity.Property(e => e.Name).HasMaxLength(256);

            entity.HasOne(e => e.MediaLibraryProviderBinding)
                .WithMany(binding => binding.ProviderListMemberships)
                .HasForeignKey(e => e.MediaLibraryProviderBindingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaProviderOperation>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.Status, e.NextAttemptAt });
            entity.HasIndex(e => e.MediaLibraryProviderBindingId);
            entity.HasIndex(e => e.BatchId);

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            if (Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            {
                // Keep SQLite's timestamp format and allow SQL to order and compare UTC values.
                var timestamp = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, string>(
                    value => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", System.Globalization.CultureInfo.InvariantCulture),
                    value => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal));
                entity.Property(e => e.CreatedAt).HasConversion(timestamp);
                entity.Property(e => e.UpdatedAt).HasConversion(timestamp);
                entity.Property(e => e.LastAttemptAt).HasConversion(timestamp);
                entity.Property(e => e.NextAttemptAt).HasConversion(timestamp);
            }

            entity.HasOne(e => e.MediaLibraryProviderBinding)
                .WithMany(binding => binding.ProviderOperations)
                .HasForeignKey(e => e.MediaLibraryProviderBindingId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaObservation>(entity =>
        {
            entity.HasKey(e => e.Id);

            // Deduplicate stable-ID observations per user per site.
            entity.HasIndex(e => new { e.UserId, e.SiteIdentifier, e.SiteMediaId })
                .IsUnique()
                .HasFilter("\"SiteMediaId\" IS NOT NULL");

            entity.HasIndex(e => new { e.UserId, e.MatchStatus });
            entity.HasIndex(e => new { e.UserId, e.CreatedAt });
            entity.HasIndex(e => e.UpdatedAt);

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(e => e.UpdatedAt).IsConcurrencyToken().HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.MediaTitle)
                .WithMany()
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasMany(e => e.Candidates)
                .WithOne(c => c.MediaObservation)
                .HasForeignKey(c => c.MediaObservationId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasMany(e => e.Episodes)
                .WithOne(e => e.MediaObservation)
                .HasForeignKey(e => e.MediaObservationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MediaObservationCandidate>(entity =>
        {
            entity.HasKey(e => e.Id);

            entity.HasIndex(e => new { e.MediaObservationId, e.Score });

            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP");

            entity.HasOne(e => e.MediaTitle)
                .WithMany()
                .HasForeignKey(e => e.MediaTitleId)
                .OnDelete(DeleteBehavior.Restrict);
        });

    }

    private void UpdateUserTimestamps()
    {
        var now = DateTime.UtcNow;

        foreach (var entry in ChangeTracker.Entries<User>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAt = now;
            }
        }
    }

    private void PrepareChanges()
    {
        foreach (var entry in ChangeTracker.Entries<PlaylistEntry>())
        {
            if (entry.State == EntityState.Added && entry.Entity.OwnerUserId == 0 && entry.Entity.Playlist is { } playlist)
                entry.Entity.OwnerUserId = playlist.UserId;
        }
        UpdateUserTimestamps();
        UpdateProviderCatalogProjections();
    }

    private void UpdateProviderCatalogProjections()
    {
        foreach (var entry in ChangeTracker.Entries<ProviderCatalogItem>())
        {
            // A legacy row can have facts but no search projections until EF saves it.
            if (entry.State != EntityState.Added
                && (entry.State != EntityState.Modified
                    || (entry.Entity.NormalizedTitle is not null && !entry.Property(item => item.FactsJson).IsModified)))
            {
                continue;
            }
            var normalized = ProviderCatalogNormalizedFacts.FromJson(entry.Entity.FactsJson);
            entry.Entity.NormalizedTitle = normalized.Title;
            entry.Entity.NormalizedArtist = normalized.Artist;
            entry.Entity.NormalizedIsrc = normalized.Isrc;
            entry.Entity.NormalizedMusicBrainzRecordingId = normalized.MusicBrainzRecordingId;
        }
    }

    private EntityEntry<MediaTitle>[] GetTitlesWithAliasChanges()
    {
        return ChangeTracker.Entries<MediaTitle>()
            .Where(entry => entry.State == EntityState.Added
                || (entry.State == EntityState.Modified
                    && (entry.Property(title => title.CanonicalTitle).IsModified
                        || entry.Property(title => title.OriginalTitle).IsModified
                        || entry.Property(title => title.Synonyms).IsModified)))
            .ToArray();
    }

    private static Guid[] GetExistingTitleIds(EntityEntry<MediaTitle>[] changedTitles) =>
        changedTitles.Where(entry => entry.State == EntityState.Modified)
            .Select(entry => entry.Entity.Id)
            .ToArray();

    private void DetachTrackedTitleAliasProjections(EntityEntry<MediaTitle>[] changedTitles)
    {
        if (changedTitles.Length == 0)
        {
            return;
        }

        // After a reload or retry, only the current database rows can be used as the baseline.
        var titleIds = changedTitles.Select(entry => entry.Entity.Id).ToHashSet();
        foreach (var entry in ChangeTracker.Entries<MediaTitleAlias>()
            .Where(entry => titleIds.Contains(entry.Entity.MediaTitleId)).ToArray())
        {
            entry.State = EntityState.Detached;
        }

        foreach (var entry in ChangeTracker.Entries<MediaTitleAliasWord>()
            .Where(entry => titleIds.Contains(entry.Entity.MediaTitleId)).ToArray())
        {
            entry.State = EntityState.Detached;
        }
    }

    private void UpdateTitleAliases(EntityEntry<MediaTitle>[] changedTitles)
    {
        if (changedTitles.Length == 0)
        {
            return;
        }

        var trackedAliases = ChangeTracker.Entries<MediaTitleAlias>().ToLookup(entry => entry.Entity.MediaTitleId);
        var trackedWords = ChangeTracker.Entries<MediaTitleAliasWord>().ToLookup(entry => entry.Entity.MediaTitleId);
        foreach (var entry in changedTitles)
        {
            var title = entry.Entity;
            var desiredAliases = title.Synonyms.Append(title.CanonicalTitle).Append(title.OriginalTitle)
                .Select(MediaTitleAlias.Normalize)
                .Where(alias => alias.Length > 0)
                .ToHashSet(StringComparer.Ordinal);
            var desiredWordKeys = desiredAliases.SelectMany(alias => alias.Split(' '))
                .Distinct(StringComparer.Ordinal)
                .Select(MediaTitleAlias.LookupKey)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var aliasEntry in trackedAliases[title.Id])
            {
                if (!desiredAliases.Remove(aliasEntry.Entity.NormalizedTitle))
                {
                    MediaTitleAliases.Remove(aliasEntry.Entity);
                }
            }

            foreach (var alias in desiredAliases)
            {
                var family = MediaTitleAlias.ReadSeasonPart(alias)?.Season;
                MediaTitleAliases.Add(new MediaTitleAlias
                {
                    MediaTitle = title,
                    MediaTitleId = title.Id,
                    NormalizedTitle = alias,
                    NormalizedKey = MediaTitleAlias.LookupKey(alias),
                    SeasonFamily = family,
                    SeasonFamilyKey = family is null ? null : MediaTitleAlias.LookupKey(family)
                });
            }

            foreach (var wordEntry in trackedWords[title.Id])
            {
                if (!desiredWordKeys.Remove(wordEntry.Entity.WordKey))
                {
                    MediaTitleAliasWords.Remove(wordEntry.Entity);
                }
            }

            foreach (var wordKey in desiredWordKeys)
            {
                MediaTitleAliasWords.Add(new MediaTitleAliasWord { WordKey = wordKey, MediaTitleId = title.Id });
            }
        }
    }
}
