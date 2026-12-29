# Music playlist sync architecture

See [playlist sync recovery](playlist-sync-redesign.md) for the storage model, verification rules and upgrade procedure.

## Implemented flow

The implementation below supersedes the historical audit in this document.

1. Adding a Spotify or YouTube Music playlist creates one Cantaro playlist and a link bound to the provider's account and playlist IDs. Adding it again reuses that identity. Attach an existing copy after previewing the initial contents and choosing a sync direction. An active link to another Cantaro playlist blocks attachment.
2. Saving a new import or export wakes `MusicSyncJobWorker`. Committing an import wakes `PlaylistSyncScheduler` to check the other connected platforms. Both workers still poll for work saved by another instance. **Sync all** and **Sync now** queue the existing linked copies and wake the scheduler. A cooldown delays only the affected platform.
3. `PlaylistSyncCoordinator` captures the selected lists concurrently, then matches and merges complete reads in a stable order. A failed read cannot establish removals. Each link has its own accepted membership and direction. An uncertain recording or repeated occurrence stays protected while the planner moves, removes and adds other songs. The owner can keep a saved Spotify match or keep two YouTube entries separate, and undo the choice later. Unavailable songs keep their existing membership when Cantaro can identify them.
4. Destination lookup reuses current verified recording associations before searching. User snapshots and confirmed destination choices remain scoped to their owner and playlist. A search result can supply shared provider metadata without proving that it is the same recording. Recording association verification and the matching engine make that separate decision. Concurrent playlist lookups for the same observation are serialized within an API process and recheck saved evidence before searching. The writer sends the resolved subset and retains unresolved entries in Cantaro. Failed lookups remain checkpointed during an unfinished pass; a later daily run may search unresolved entries again.
5. Playlist membership and order updates preserve the IDs and added times of retained entries. Matching checkpoints use the saved post-resolution metadata, and retries count completed checkpoints and known destination identities before doing more work.
6. The playlist lease serializes sync across application instances. Cantaro verifies the remote account and revision and saves an intent before writing. The planner uses targeted edits and batched additions where it can identify the existing items. It saves Spotify snapshot IDs and YouTube playlist item IDs as changes succeed. A full replacement requires a complete unprotected target. A fresh read verifies interrupted writes before retry. See [recovery and upgrade rules](playlist-sync-redesign.md#merge-and-verify-changes).
7. Cantaro creates missing counterparts on connected accounts during automatic sync. A durable reservation prevents repeated creation after an uncertain response. The owner can attach the resulting playlist after reviewing it. A definite creation failure remains visible and can be retried.
8. Adding or removing a track in the web app or extension updates the canonical playlist and its revision. For an enabled playlist, Cantaro schedules a full run for 30 seconds after the edit, keeps an earlier due time if one exists, and respects each link's retry time. Cantaro deduplicates tracks by default. Enabling duplicates permits repeated entries, and removing one occurrence uses its entry ID.
9. A rename first refreshes linked copies into Cantaro. Confirmation is bound to the resulting revision, account identities and names. Confirmed names become durable per-link work. Remote name changes require a decision before propagation. Rejected names are remembered. External applications can still rename their own copies; Cantaro cannot lock their interfaces.
10. Disconnect clears credentials, retires the captured source lists and pauses links while retaining canonical playlists by default. Reconnecting the same account resumes its links. Unlink and disconnect reviews offer remote deletion where supported and canonical deletion when no other retained platform remains. Cantaro does not offer remote deletion for Spotify playlists.

Two copies of the same YouTube video share a video ID. Each has its own playlist item ID. If the original copy becomes unavailable and someone adds a readable copy, Cantaro keeps the original playlist item ID and its link to the local entry. A verified receipt for that account and playlist can identify the video in the new copy. That receipt alone cannot transfer the original entry's membership or authorize a future export.

When duplicates are enabled and Cantaro can identify each copy, it compares the previous playlist item IDs even after a local or remote deletion. If Cantaro and YouTube each remove a different copy, both removals apply. If YouTube replaces a copy during sync, Cantaro stops before writing. On the next complete read, a replacement with a new playlist item ID counts as an addition.

Attach, create, and rename confirmations reject stale or expired previews. Refresh the preview and review the current state before confirming again. If link initialization needs review after a failed attempt, retry with a fresh preview and the original direction and initial contents.

YouTube can confirm creation before it returns the new playlist in a read. Cantaro saves the returned ID immediately. If YouTube cannot find that ID on the first read, the link shows **Waiting for YouTube**. Cantaro schedules up to four more reads with delays of 1, 5, 15 and 30 seconds. The retry window lasts two minutes. These reads cannot create another playlist. An empty metadata result never counts as an empty playlist.

YouTube can also accept changes before its reads reflect them. Cantaro records the acknowledgement separately from the verified playlist contents. When a read is incomplete or still shows the previous contents, the link shows **Checking changes on YouTube**. Cantaro uses the same bounded retry schedule to check the result without sending the changes again. If it still cannot confirm the write, it keeps the pending changes and asks the owner to check the playlist. A failed write or an independent edit follows the usual recovery rules.

Spotify can return the updated song list while both metadata reads still show the previous playlist version. After Spotify confirms the final request, Cantaro keeps the returned version and the previous receipt. If either the songs or the version lag, the link shows **Checking changes on Spotify**. Cantaro retries the read on the same schedule. It verifies the account, playlist, version and song order before clearing the pending change. A different version or song order goes through the normal recovery checks. A partial batch or a missing write response does not start this confirmation window.

Idle sync workers normally check for work every 15 seconds. The same query also finds the earliest eligible link retry within that interval. When nothing is due yet, the worker waits until that retry or a new request. It rechecks eligibility and the playlist lease before running the job. A future manual retry cannot delay work that is already due.

After **Sync all** or **Sync now**, the visible playlist page checks Cantaro every two seconds for the first 12 seconds of queued or running work, then every five seconds. Scheduled checks still honor their retry times. These status requests never contact the platforms. The page refreshes library data when a link finishes, including when it finishes before the initial response arrives.

If the link remains unavailable, **Check and sync** verifies the saved playlist ID with the original account before queuing a normal sync. The check preserves the last accepted contents, saved choices and evidence of interrupted writes. Cantaro never uses a matching title to select a replacement.

Import and export results distinguish unmatched songs from changes held for review. A partial sync can have zero unmatched songs. In that case the activity view identifies the reason, such as unavailable Spotify items or an incomplete read, and directs the owner to the relevant playlist. Only an outstanding match count without a blocking issue produces the retryable `unmatched_tracks` result.

- `MusicPlaylistSync:Enabled=false` pauses the playlist scheduler and music sync job worker. It also rejects manual requests to run playlist sync.
- `MusicPlaylistSync:AutomaticEnabled=false` pauses automatic full runs and automatic counterpart creation retries. Explicitly queued link work can still run.
- `TrackMatching:WorkerEnabled=false` disables the background track matching worker at startup independently of playlist sync. Destination lookup during playlist sync still runs.

The migration binds existing mappings to their user and external account, retains their IDs, adopts old import links as two-way links, and schedules their first daily run one day later. Existing links begin without an invented baseline, so their first complete read combines contents instead of inferring historical removals.

Separate deployments with separate databases cannot coordinate their leases. Only one deployment should actively sync a given set of remote playlists. Another deployment can adopt existing copies through explicit attach; matching names never establish ownership.

### Shared catalog data and user data

`ProviderCatalogItem` stores shared provider metadata once per provider and external ID. It does not require a Cantaro Track. Spotify application-token responses, explicitly public YouTube video responses, and MusicBrainz responses can populate it. These acquisition paths establish that the metadata belongs in the shared catalog. A user's playlist payload, page title, or manual choice does not. An unlisted video's account snapshot remains user data.

The provider item also holds its optional recording reference and the evidence for that association. There is no separate `TrackSourceIds` table. A new recording can originate from a verified provider response. Adding another provider item to an existing recording requires independent recording identifiers and compatible title, credits, and version evidence. Similarity alone can support a user's match or destination choice. It cannot create a shared association. Conflicted associations retain their diagnostic target but cannot supply trusted identity or display.

Reading a selected provider playlist writes an owned `TrackObservation` source reference and matching job under `(OwnerUserId, SourceType, ExternalId)`. `Public` input references independently acquired shared metadata and stores no copied title, artist, artwork, duration or payload. `Private` input stores the owner's display fields and an allowlisted matching remainder. `Reference` stores identity only, with no matching input. Alice and Bob can therefore reuse one shared provider item while retaining different private inputs. `ObservationInput` builds an operation's values from explicitly loaded records; entity getters never fetch data. The job's `TrackId` retains the result needed by recognition without a playlist.

An acknowledged YouTube entry can still lack matching input after a catalog migration. When the receipt and the current entry identify the same owner's original YouTube observation, a fresh public `videos.list` response can restore its metadata reference. Cantaro queues that observation for matching in the same transaction. The receipt still protects the existing slot and grants no permission to export it elsewhere. Unavailable videos keep their slots.

Library, detail, related-recording, lyrics, and search paths use current verified catalog metadata or eligible input owned by the requesting user. Display and search select shared metadata by ordinal `SourceType`, then `ExternalId`. PostgreSQL search uses the `C` collation for those keys. Song search filters and ranks in SQL before applying its result limit.

Public matching candidates retain a catalog reference and revision rather than copying the response. Acceptance reloads the record and rejects changed or expired facts. Private candidates retain only the input needed for review. Artist identities live in `ArtistProviderLinks`, including MusicBrainz IDs. Recording credits and conflict diagnostics reference provider item revisions and credit positions instead of copied per-source payload dictionaries. Canonical credit order, credited name, role and join phrase remain recording data; composition writing credits remain separate.

Composite foreign keys enforce playlist-entry ownership, observation provider-key consistency, account owner/provider bindings and accepted-candidate ownership. The link's external account ID remains a saved binding: reconnecting credentials to another external account must not change that binding. Database constraints enforce the relationships; normal account validation still checks current credentials before provider calls.

`PlaylistEntries.TrackId` supplies playlist recording identity. Destination authorization does not fall back to `TrackObservations.TrackId`; that field remains the observation processing result for recognition and matching.

Destination resolution prefers a current manual choice, usable owned input, an automatic scoped receipt, a verified recording association, then a fresh search. A verified Spotify association can therefore supply Bob's destination without another search or a Spotify import owned by Bob. Bob still needs his own connected account and permission to write its playlist. Alice's credentials and private inputs supply neither.

Manual confirmation never creates a shared provider association or artist identity. Repeated explicit choices in the same playlist can reuse its sole current confirmed recording, while every entry still requires its own confirmation. Export receipts and the export-attempt ledger prevent reading Cantaro's own exports back as independent recording evidence.

Cantaro uses the Spotify album release date, YouTube video publication date or MusicBrainz first release date to set the maximum time between catalog checks. The interval starts at one day for a new release. It rises to 7, 30, 90, 180 and 365 days at ages 7, 30, 90, 365 and 730 days. Spotify and YouTube have a 30-day ceiling. Missing or imprecise dates have a seven-day ceiling.

Changed facts reset the interval to one day. An unchanged result at the deadline advances one step toward the maximum. Only a successful public catalog check renews verification. A playlist read still checks availability. A failed request leaves the previous deadline in place.

Expiry blocks shared use of the metadata. It does not mean the user removed the track. Before matching playlist entries, Cantaro rechecks expired Spotify records that support previously acknowledged entries. If a check fails temporarily, Cantaro can retain the exact entry on the same account and playlist without authorizing another export. A withdrawal or conflicting recording still blocks reuse.

When Spotify returns multiple copies of a track with expired evidence, Cantaro pairs each occurrence with its saved entry in playlist order. The counts must agree, each entry must be distinct, and all copies must identify the same recording and observation. Cantaro stops the read if it cannot verify those conditions.

While verification is pending, Cantaro imports confirmed additions and removals and keeps the last agreed order of the remaining entries. Once verification succeeds, Cantaro compares the Spotify order and the local order with that saved order. If both sides changed the order differently, Cantaro asks the user to choose before it writes to Spotify.

Changes to recording evidence increment the catalog revision and invalidate dependent associations and automatic checkpoints. Spotify can refresh artwork and display links without invalidating the recording if the other facts and verification source still agree. Revalidation compares fresh public facts with stored independent evidence before reusing the recording. New association anchors retain title, artist, duration, recording identifiers, version flags and structured credit comparison inputs. They exclude albums, provider and artwork URLs, and raw credit payloads. The anchor remains a frozen comparison against later provider responses. Cached Spotify search results must still reference a current public catalog revision.

### Deploy-time cutover

The next deployment performs one coordinated conversion while writers are stopped. There is no gradual-repair flag, old importer or old proof format accepted by the running application.

1. Stop the old API and workers and retain a database backup. Rehearse the migration against a restored copy before the production cutover.
2. Run `Cantaro.MigrationService`, which calls `CatalogReductionMigrator.ApplyAsync`. A database from before PR178 first applies the existing ownership cutover. That historical step derives owners from entries and retained receipts, splits shared user references, discards uncertain old payloads and recovers usable acknowledgments before clearing old checkpoints. A database already at the shared-catalog schema does not repeat those clears.
3. The reduction migration combines provider items and recording associations, removes duplicate recording display columns, backfills MusicBrainz provider links, converts private/public inputs and candidates, and adds relationship constraints. Valid existing matching work remains. It aborts on inconsistent ownership, provider keys, accepted candidates or artist identities rather than guessing a repair. Unverified private payloads cannot populate shared facts.
4. The migration process validates old version-3 scopes and fingerprints before creating reusable version-4 choices. A scope-valid manual choice with a stale fingerprint becomes current membership history with an explicitly nonreusable fingerprint. It protects the entry's recording from rematching but grants no export permission. Foreign or malformed scopes remain unusable. Schema conversion and proof conversion share one database transaction. Plain EF migration of a populated database with choices refuses and directs the operator to the migration service. Fresh databases and databases without choices can use ordinary EF migrations.
5. Compare exact entry IDs, order, duplicates, added times, recording membership, baseline/pending receipts, account bindings and export-attempt keys against the backup. The migration asserts these invariants too. Start the new application only after rehearsal and comparison pass. Normal provider reads then acquire shared or private input. Expired credentials do not prevent the database conversion.

The reduction refuses schema downgrade because it cannot reconstruct discarded copies safely. Rollback requires the pre-deployment backup and old application binary.

Implementation: [coordinator](/D:/opensource/Cantaro/src/Cantaro.Api/Services/PlaylistSyncCoordinator.cs), [scheduler](/D:/opensource/Cantaro/src/Cantaro.Api/Services/PlaylistSyncScheduler.cs), [lifecycle](/D:/opensource/Cantaro/src/Cantaro.Api/Services/PlaylistLinkLifecycleService.cs), [migration](/D:/opensource/Cantaro/src/Cantaro.Api/Migrations/20260925194708_AddCanonicalPlaylistSync.cs).

### Validation on 25 September 2026

- The full backend suite passed 905 tests. The final rename guards then passed the 16-test lifecycle suite. Provider and coordinator tests use controlled provider responses and mutations, including partial writes, incomplete snapshots, account changes, duplicates, and retries.
- `bun run check` passed across ClientShared, Web and the browser extension. This includes 8 shared tests, 10 web tests and 245 extension tests, TypeScript checks, Web ESLint and production builds.
- `bun run check:fallow` passed its source-size and CSS checks, then stopped on the existing ClientShared findings: one duplicated media filter block and 12 complexity findings. Separate Web and extension Fallow checks passed. No suppression was added for new sync code.
- The migration passed a transactionally rolled-back dry run against development PostgreSQL, then applied through the Aspire migration service. All 9 playlists, 1,808 entries and 3 mappings remained intact. Existing mappings have the correct user and external account identities. EF reports no pending model changes.
- The API started healthy. The existing in-app browser showed one 32-song Løb, its two-way YouTube link, daily schedule, attach choices, unchecked deletion options, and consistent compact YouTube/Spotify cards. The 390-pixel layout had no horizontal document overflow. The browser reported no errors during the final check.
- Background playlist work was disabled during browser validation, then the original development configuration was restored. No live provider playlist was changed by validation. The three migrated playlists are scheduled for their first daily run on 26 September at 22:02 Europe/Copenhagen time, assuming the development app is running.

### PostgreSQL transaction fix on 25 September 2026

The first live manual sync exposed a failure the in-memory coordinator tests did not cover. Npgsql's retrying execution strategy rejected the coordinator's explicit transactions and returned HTTP 500. Import, link initialization, reconciliation and order resolution now use a shared atomic transaction scope that suppresses command-level retries. A failed attempt rolls back instead of replaying partially saved tracked entities. Provider calls remain outside the transaction. Transient database failures qualify for the scheduler's persisted retries, which start from a fresh context and provider read.

The existing backend suite passed 909 tests. Five new tests passed against an isolated PostgreSQL database with retries enabled, covering all four transaction paths and retention of the original entries after a replacement fails its foreign key constraint. Three new classifier tests passed for transient and permanent database failures. After restarting Aspire, a live YouTube sync of Løb completed at 22:15 on 25 September. The browser showed `Synced · 32 of 32 tracks`, with the error cleared and controls enabled.

### Shared matching on 26 September 2026

Canonical resolution and playlist destination lookup now call `TrackMatchDecisionEngine`. It applies the same metadata parser, scorer, identity-family grouping, threshold and ambiguity rules. Provider search clients still handle their own query syntax and transport. MusicBrainz also uses the shared decision to decide whether a search has enough evidence to stop. Local track reuse uses the same decision rules for metadata fallback while retaining provider-ID lookup and distinct-track collision checks.

YouTube imports and destination search results retain the video description separately from the uploader. `TrackObservationParser.ParseSearchHypotheses` uses `YouTubeDescriptionArtistEvidenceParser` to extract performer credits anchored to the song title. Those hypotheses feed provider queries and the shared scorer. Conflicting artist evidence blocks automatic acceptance. The original video's version and playback markers remain part of every derived hypothesis. The video description is not copied into canonical track descriptions.

Cantaro can accept an equivalent title with compatible artist credits and a matching version regardless of duration. A music video can have a longer introduction or ending than the recording. When titles differ, the default automatic match rule requires both durations to be known and within 10 seconds. Duration alone cannot resolve conflicting credits, different versions or competing recording identities.

Among equivalent YouTube copies, Cantaro prefers an artist release over a closer-duration fan upload. It checks for a matching VEVO or Topic channel, or an artist channel with an official release label. A title claiming "official" is insufficient on its own. Duration breaks ties between equally supported copies. An added upload label like "music lyrics" can describe the same song. A trailer, teaser or promotional clip is excluded from automatic matching when that label is extra information about the upload.

When YouTube and Spotify list the same artists, Cantaro recognizes "and" and "&" between title words and compares matching soundtrack credits written in parentheses or after a dash. An explicit "TV size" label identifies a separate cut.

Cantaro checks version labels on the song title after separating the performer. For example, the word "Clean" in "Clean Bandit" says nothing about the recording. A named live performance must match the venue in the source title. A shorter Spotify search query can find candidates but cannot remove the original version or collaborator requirements.

Existing observations without a description receive it on a subsequent complete YouTube read. This change does not rewrite previously accepted identities or force remote playlist writes. The earlier description experiment is historical; production regression tests cover the shared behavior.

The playlist match review also fetches missing YouTube description evidence on demand and stores it before searching. Its search field displays the preferred parsed title and artists. Submitting that unchanged suggestion uses automatic provider queries; an edited query uses the user's search text. Reviewing results does not save a track identity or write to a remote playlist.

Catalog title and artist fields remain separate when scored. A dash in a Spotify or MusicBrainz title does not introduce an artist credit. YouTube cover titles can drop clearly separated franchise context for search while retaining their cover markers, and an explicit `Cover Artist:` description credit identifies the performer rather than the source composer.

For exact-title catalog results with an ISRC, a missing explicitly featured credit can be accepted when every primary artist remains present. Missing primary collaborators, different performers and incompatible versions still block acceptance. A named `A x B (Creator Mashup)` can also match `A - B Edit` when both work names and the catalog creator agree. This does not make generic mashups, edits and remixes interchangeable.

Validation passed 1,013 backend tests; five PostgreSQL-specific tests were skipped without their test database configuration. Regression cases cover the 160/202-second Everything Goes On match, description-backed Mortals queries to Spotify and MusicBrainz, local track reuse, YouTube candidate descriptions, conflicting credits and alternate versions. Provider query tests use controlled responses, not live catalog calls. The Web Fallow check found no dead code or duplication.

## Historical audit and agreed design

Reviewed on 25 September 2026 before implementing the coordinator described above. This audit included the earlier uncommitted outbound-sync changes. The initial audit used read-only transactions. Following the user's review, the obsolete, unlinked 31-entry development Løb was deleted after verifying that all its entries remain in the linked 32-entry copy. No remote provider playlist was changed. The following sections retain the original findings and agreed requirements as historical context.

Cantaro has the basic entities for one playlist with several platform copies, but its current sync behavior does not implement that product model. It has manual imports, manual exports, and a separate YouTube-specific edit path. Playlist identity can be lost when account bindings disappear. Automatic change detection, reconciliation between independently edited copies, and propagation to every connected platform are missing.

The recent destination-picker correction made manual export safer. It did not complete the unified sync architecture described in AGENTS.md.

## The two Løb records

At the time of the audit, these were two persisted Cantaro playlists, not two cards for one playlist. The older row below has since been deleted at the user's request.

| Record | Created, UTC | Last updated, UTC | Entries | Current platform link |
| --- | --- | --- | --- | --- |
| `5234c1ed-a03b-4f68-8955-ee97b398cff3` | 15 Aug, 21:14 | 23 Aug, 14:34 | 31 | None |
| `81dbb863-9352-43a5-ab1b-57a026c5a3b9` | 30 Aug, 21:11 | 25 Sept, 18:11 | 32 | YouTube, `import_only` |

Both contain entries with `SourceService = youtube`. All 31 entries in the older playlist occur in the newer playlist at the same positions, matched by observation or canonical track identity. The newer playlist adds `TE PIENSO`, YouTube video `bn359vfUGRg`, at position 31. The current YouTube mapping points to playlist `PLhONi4_aXakn_iU-v5SqJmVlTASybxgHR` on connected account row 6.

The older playlist is therefore consistent with a stale import of the same playlist. Both records existed before today's UI changes; today's refresh updated the newer record to 32 entries.

The strongest historical explanation is the applied migration `20260830161236_BindMusicSyncJobsToAccountsAndAddHistory`. It explicitly deletes all playlist mappings and sync jobs while retaining playlists and their entries. The next import cannot find the old identity and creates a new playlist. Its date fits the newer Løb record. The database records that the migration ran, but not its execution timestamp or the deleted mapping, so the exact historical cause remains an inference. YouTube disconnect can produce a similar orphan by deleting the account and cascading deletion of its mappings.

The display adds confusion:

- `Cantaro only` means the API returned no mapping. It does not prove that the playlist was created in Cantaro or has no provider origin.
- YouTube import does not populate `Playlist.ImportedFromService`. Both Løb rows have a null value, despite their YouTube entries.
- The two pictures are stock fallback artwork selected by an ID hash. They are not evidence that these are different provider playlists.
- The directory says Cantaro keeps platform copies aligned, which overstates the implemented behavior.

Evidence: [mapping reset migration](/D:/opensource/Cantaro/src/Cantaro.Api/Migrations/20260830161236_BindMusicSyncJobsToAccountsAndAddHistory.cs:14), [YouTube mapping lookup and create](/D:/opensource/Cantaro/src/Cantaro.Api/Services/YouTubePlaylistSyncService.cs:91), [library projection](/D:/opensource/Cantaro/src/Cantaro.Api/Services/MusicLibraryQueryService.cs:50), [artwork selection](/D:/opensource/Cantaro/src/Cantaro.Web/src/music/musicPresentation.ts:72), [directory copy](/D:/opensource/Cantaro/src/Cantaro.Web/src/music/MusicPlaylistsDirectory.tsx:19).

## What is stored today

| Entity | Current responsibility | Limitation relevant to sync |
| --- | --- | --- |
| `Playlist` | Cantaro playlist ID, owner, name, description, timestamps, optional import origin | No canonical content revision or record of changes since the last sync |
| `PlaylistEntry` | Ordered membership referencing a canonical track and/or its provider observation | Import deletes and recreates entries; source occurrence identity is not preserved as a durable per-platform membership mapping |
| `ServicePlaylistMapping` | Links a Cantaro playlist to an external playlist, with account, mode and last-sync status | Tied to credential-account row lifetime; no common baseline for detecting independent edits |
| `ConnectedServiceAccount` | Provider account identity, connection state and credentials | Removing/replacing the account can destroy or invalidate playlist links |
| `TrackObservation` | A provider item as observed, with metadata and matching state | A track observation identifies an item, not its membership changes in each remote playlist |
| `Track` / `TrackSourceId` | Canonical recording/version identity and known provider IDs | A canonical match does not guarantee an ID on every destination platform |
| `MusicSyncJob` | Durable queued import/export, progress and results | Executes requested work; does not discover changes or schedule propagation |
| `TrackMatchQueueItem` | Durable matching work, leases and bounded retries | Separate from playlist scheduling and export retries |

One `Playlist` can already have YouTube and Spotify mappings. That part of the schema is useful and should remain. The trouble is how mappings survive, how imports alter the central list, and how changes reach other mappings.

Canonical reconciliation currently removes duplicate observations and duplicate canonical tracks within a playlist. The unique canonical-track index reinforces that behavior. Consequently, native provider playlists with repeated occurrences are not represented exactly. That policy needs an explicit decision before promising exact mirroring.

Evidence: [playlist model](/D:/opensource/Cantaro/src/Cantaro.Api/Models/Playlist.cs:6), [mapping model](/D:/opensource/Cantaro/src/Cantaro.Api/Models/ServicePlaylistMapping.cs:6), [entry model](/D:/opensource/Cantaro/src/Cantaro.Api/Models/PlaylistEntry.cs:6), [canonical reconciliation](/D:/opensource/Cantaro/src/Cantaro.Api/Services/PlaylistCanonicalReconciliationService.cs:16), [mapping constraints and delete behavior](/D:/opensource/Cantaro/src/Cantaro.Api/Data/ApplicationDbContext.cs:443).

## Current execution flow

```mermaid
flowchart TD
    A[Manual platform import or refresh] --> J[Durable music sync job]
    J --> I[Look up exact account and remote playlist mapping]
    I -->|Link exists| P[Replace linked Cantaro playlist entries]
    I -->|Link missing| N[Create another Cantaro playlist and import link]
    P --> M[Resolve track identities]
    N --> M
    M --> L[Local library]
    L -->|Separate manual action| E[Outbound job]
    E --> G[Require destination track IDs]
    G --> C[Create or reuse linked remote counterpart]
    C --> W[Reconcile remote contents to Cantaro]
```

1. Connecting an account enables provider browsing. Browsing provider playlists and adding one to the Cantaro library are separate operations.
2. Import queues a durable job bound to the connected account and selected provider playlist IDs. The worker processes queued jobs and persists progress for history and SSE updates.
3. The importer finds a mapping by account and external playlist ID. If found, it updates that Cantaro playlist. Otherwise, it creates a new Cantaro playlist. Matching the name is deliberately insufficient to establish identity.
4. Refresh replaces the canonical entries with the provider snapshot. It is not a three-way merge with Cantaro edits or another provider's edits. YouTube can commit a partial import after individual item-processing failures.
5. YouTube observations needing resolution enter the matching queue. Spotify imports resolve tracks from authoritative catalog metadata. Matching may finish after the import job.
6. Nothing automatically queues exports to the other connected platforms after this import or after matching finishes.
7. A separate outbound action resolves known destination track IDs. If any are missing, export stops before creating or changing a remote playlist. Otherwise, it creates a private named counterpart when unlinked, saves its returned ID, and reconciles only that linked playlist. An ambiguous create result blocks another create to avoid duplicates.
8. Outbound YouTube reconciliation handles additions, removals and order. Spotify replaces the first batch and appends remaining batches, then checks the resulting order. These converge the remote list to Cantaro's current list; they do not merge independent remote edits against a saved baseline.

An imported link is `import_only`; a created destination is `from_cantaro`. Import rejects `from_cantaro` links, and export rejects imported source links. This prevents unsafe writes in the current implementation, but also means a Spotify edit cannot come back through a Spotify counterpart created from Cantaro. A comment mentioning `bidirectional` is not an implemented end-to-end bidirectional workflow.

There is a second write path: library add/remove endpoints directly update outbound YouTube mappings before saving the local edit, with rollback attempts if local persistence fails. They do not send equivalent changes to Spotify or use the durable outbound job path. Editing a playlist whose YouTube link is import-only changes Cantaro locally, and a later import can replace that edit.

The job worker polls existing queued work. It does not poll remote playlists for changes. `UserSettings.ScheduledSync` is stored, and the status endpoint computes `NeedsAutoSync` based on age, but neither supplies a working automatic playlist scheduler. Matching has automatic bounded retries; playlist jobs expose retryable failures and a manual retry action. Those are different systems.

Evidence: [job controller](/D:/opensource/Cantaro/src/Cantaro.Api/Controllers/SyncJobsController.cs:239), [job processor](/D:/opensource/Cantaro/src/Cantaro.Api/Services/MusicSyncJobProcessor.cs:69), [worker](/D:/opensource/Cantaro/src/Cantaro.Api/Services/MusicSyncJobWorker.cs:15), [Spotify importer](/D:/opensource/Cantaro/src/Cantaro.Api/Services/Spotify/SpotifyPlaylistSyncService.cs:54), [outbound orchestration](/D:/opensource/Cantaro/src/Cantaro.Api/Services/OutboundPlaylistSyncService.cs:25), [direct edit path](/D:/opensource/Cantaro/src/Cantaro.Api/Controllers/MusicLibraryController.cs:38), [matching queue](/D:/opensource/Cantaro/src/Cantaro.Api/Services/TrackMatchQueue.cs:198).

## What this means for Løb now

The 32-entry Løb contains 23 entries with canonical track IDs, but only 7 entries currently have a Spotify source ID attached to their canonical track. Export therefore has 25 entries without a usable Spotify mapping and will block. These tracks are not necessarily unavailable on Spotify; Cantaro has not established their destination identities.

Fixing the duplicate card alone would not deliver the expected next-day Spotify playlist. That also requires destination matching, a complete-source check, downstream propagation, scheduled execution and safe treatment of edits on either side.

Disconnect behavior is another data-lifecycle inconsistency. YouTube deletes the account and its mapping rows but leaves playlists. Spotify deletes playlists tagged as Spotify imports, potentially including a canonical playlist that also has another platform mapping. Credential removal, provider-derived data cleanup, and deletion of a user-owned canonical playlist need separate, explicit rules. Account switching also needs to preserve the identity of the old provider account rather than inheriting its links under new credentials.

Evidence: [YouTube disconnect](/D:/opensource/Cantaro/src/Cantaro.Api/Services/YouTubeService.cs:592), [Spotify disconnect](/D:/opensource/Cantaro/src/Cantaro.Api/Services/Spotify/SpotifyService.cs:293), [YouTube account replacement](/D:/opensource/Cantaro/src/Cantaro.Api/Services/YouTubeService.cs:517).

## Recommended target

One user-visible playlist should have one stable Cantaro ID. YouTube and Spotify are linked copies of that playlist, regardless of where it was first added. Cantaro stores the reconciled desired contents, while each platform link stores the last complete state that Cantaro acknowledged there. Once enabled, synchronization runs automatically once per day. Each platform link on the playlist entry has a Sync now action to run that link sooner according to its configured direction. It is not a required step in normal use.

A baseline is simply the ordered contents last acknowledged for one platform copy. For example, the last acknowledged YouTube contents were A and B. YouTube now has A and C, so B was removed and C was added. Meanwhile, Cantaro may already contain a new D from Spotify. Comparing only YouTube with Cantaro's current contents cannot establish where D came from or whether it should be removed. Keeping the earlier YouTube contents lets Cantaro apply YouTube's changes while retaining D. Item-added timestamps are useful metadata, but do not record removed items, reordering, or changes already acknowledged by a particular platform. Each link needs its own baseline because platforms can sync at different times and contain different resolved subsets.

```mermaid
flowchart LR
    Y[Existing YouTube Løb] <--> R[Read changes and reconcile]
    R <--> C[One Cantaro Løb]
    C <--> S[Linked Spotify Løb]
    T[Daily automatic scheduler] --> R
```

Keep the existing canonical models, job infrastructure and provider writers, with these changes:

- **Durable identity.** Preserve the logical platform link independently of OAuth credential deletion. Identify it by Cantaro user, platform, external account identity and external playlist ID. Reconnect to the same account resumes the link; a different account cannot inherit it. New provider counterparts attach to the existing Cantaro playlist. All its links point to that same Cantaro ID. A user can explicitly attach an existing, unlinked provider playlist as described below; a shared name is insufficient to create that relationship automatically.
- **Reconciliation state.** Add a canonical playlist revision and a last-acknowledged ordered baseline per platform link, including provider revision/snapshot information where available. A timestamp alone cannot distinguish a new addition, an intentional removal, an incomplete read or a concurrent edit.
- **One coordinator.** The daily automatic scheduler runs the pipeline: read linked copies, validate complete snapshots, compare with acknowledged baselines, resolve changes, save the new canonical revision and durably queue affected platform writes. A per-platform Sync now action runs that link immediately according to its direction, using the same reconciliation checks. It does not force an unconditional overwrite or trigger manual writes to every other platform. Local edits mark affected links pending for the daily run or an explicit Sync now, replacing the special direct YouTube write path. Import and lookup completion during a scheduled run continue its downstream work without another user action. An explicit attach/setup action may perform its initial sync immediately.
- **Automatic destination lookup and partial sync.** Store every imported item in Cantaro, even when its destination identity is unknown. Reuse the existing track identity and resolver infrastructure to search the destination catalog, accept sufficiently reliable matches, and store provider metadata and source IDs against the same canonical track. Do not add another matching page or require the user to clear a review queue. Sync all confidently resolved items now, retain unresolved items centrally, and retry eligible lookups automatically with backoff. Ambiguous results are skipped rather than guessed. Show a compact per-platform result such as 29 of 32 tracks, with optional details; an unresolved item does not block the rest of the playlist. Persist the acknowledged exported subset and unresolved omissions separately so an absent destination item is not mistaken for a user deletion. A later successful lookup automatically queues that item for the same linked playlist.
- **Change handling.** Apply the selected direction and initialization policy. Propagate intentional track removals and merge independent additions automatically. An unchanged copy is not a conflicting edit. Do not interpret inaccessible/private items, unresolved destination tracks, or partial reads as intentional deletion. Daily snapshots describe the observed final contents; do not invent intermediate add/remove events that are not observable. Restrict attention requests to concrete disagreements such as incompatible reorderings or differing proposed names. Preserve the last agreed order for the disputed ordering while safe membership changes continue. Renames require confirmation as specified below. Whole-playlist deletion and disconnect follow explicit lifecycle choices rather than ordinary track-removal rules.
- **Reliable propagation.** Persist canonical changes and downstream work together. Pin jobs to the canonical revision and remote account, serialize work per logical playlist, retry transient failures with a bounded budget, and recheck state before writing. Record origin and acknowledged versions so a write observed on the next poll does not become a new edit loop. Advance the baseline only after verifying the remote result.
- **Scheduling.** Check enabled linked playlists once per day, respect provider limits and retry delays, and reuse the coordinator. Persist the next due time so a restart does not create another full daily run. Retries resume already-started work with backoff. Schedule newly connected platforms to create missing counterparts for enabled playlists, except links the user explicitly removed or whose remote playlist was deleted. Show last success, pending work, unresolved track counts, reconnect-required and failed states per platform without another mandatory matching workflow.

The desired example becomes: a YouTube addition differs from its last acknowledged baseline; Cantaro accepts it into Løb; matching finds the Spotify recording; a durable job adds it to Løb's linked Spotify playlist; verification advances the Spotify baseline. A change made on Spotify follows the same route in reverse. The user still sees one Løb.

Attaching an existing platform playlist is a deliberate setup action on the selected Cantaro playlist. Offer only provider playlists not already linked to another Cantaro playlist for that provider account. Display already-linked playlists as unavailable with a link to their owner. Enforce uniqueness in the database and recheck it inside the attach transaction, so two simultaneous requests cannot claim the same remote playlist. Reattaching the same remote playlist to the same Cantaro ID is idempotent.

Separate two choices during attachment:

| Choice | Options | Purpose |
| --- | --- | --- |
| Ongoing direction | Two-way by default; platform to Cantaro; Cantaro to platform | Determines which future changes automatically propagate |
| Initial contents | Combine both by default; start from platform; start from Cantaro | Establishes the first baseline when the two existing lists already differ |

Show the first-sync additions and removals before applying a choice that replaces contents. Linking itself must not silently overwrite either list. After initialization, future runs use the selected direction and stored baselines automatically. Attaching several lists can therefore preserve one canonical Cantaro identity without restoring the old unrestricted destination-overwrite form.

For dev-to-production continuity, production can attach an existing external playlist by its real provider/account identity instead of creating another copy. If the same Cantaro UUID must survive the move, transfer the canonical playlist and mapping records while retaining that UUID; provider titles alone cannot reconstruct it. If production already has the canonical playlist, explicitly attach the existing provider copy to that production ID. Authenticate in production independently, fetch fresh contents, and establish or validate the baseline before writes resume. Pause syncing that link in development before handing it to production. A database uniqueness constraint protects one instance; two independent databases cannot enforce exclusive ownership against each other without shared coordination. The supported handover should have one active writer, rather than relying on an unsupported provider metadata tag or allowing both environments to write concurrently.

The user selected deduplication by default, with an Allow duplicate tracks setting per playlist. Deduplication keeps the first occurrence of the same canonical recording in playlist order; distinct recordings or versions are not duplicates merely because they have the same title. Enabling duplicates preserves intentional repeated occurrences and their positions. The existing unconditional unique canonical-track index and reconciliation code must therefore support the setting, using occurrence-level identities when duplicates are allowed. Changing this setting is a deliberate playlist edit and follows the normal allowed sync direction.

The user selected these lifecycle rules:

| Event | Behavior |
| --- | --- |
| An intentional track removal | Propagate it to the other linked copies allowed by their direction. Unknown matches, inaccessible items and incomplete reads do not establish a removal. |
| A linked playlist is confirmed deleted on a provider | Stop syncing that link and do not recreate it automatically. Retain Cantaro and other copies. If it was the last retained platform link, ask whether to keep the Cantaro playlist or delete it too; retain it while awaiting the choice. |
| The user unlinks a playlist or disconnects a platform | Offer to keep or delete the linked remote playlist(s), with keep as the default. Scope deletion to the affected linked playlists, never unrelated account playlists. For every canonical playlist losing its last retained platform link, also offer to keep or delete its Cantaro copy. |
| The user starts a rename in Cantaro | First refresh the affected linked copies into Cantaro according to their allowed direction, including reading current names. Keep rename submission unavailable until that refresh succeeds. Then show the current names, proposed name and affected links for confirmation, and queue the approved rename. |
| A platform rename is discovered during sync | Import the observed name as a proposal and prompt before propagating it, showing the current names and affected links. Content sync can continue while the name awaits confirmation. |

An expired connection, inaccessible account or incomplete provider listing does not prove that a playlist was deleted. Only a confirmed deletion offers the last-platform cleanup choice. Temporarily paused or reconnect-required links retain their identity. Explicit unlink/deletion records must remain distinguishable from a platform that has never had a counterpart so automatic creation cannot undo the user's decision.

On disconnect, perform any explicitly requested provider deletions while credentials are still usable, then disconnect. Record and report individual failures; do not claim that deletion succeeded or erase the pending outcome. Account-wide disconnect should collect the remote/local choices in one review rather than a sequence of repeated dialogs. Removing one of several links must never delete the other remote copies or the canonical playlist without a separate explicit request.

Playlist names are metadata, not identity. Links remain stable while a rename is pending because they use Cantaro and provider IDs. Remember a confirmed or rejected rename proposal so the same unchanged name does not prompt again every day; a later new proposal can be reviewed separately.

The pre-rename refresh runs immediately rather than waiting for the daily schedule. A failed read or reconnect-required affected link leaves rename submission blocked with a retry or reconnect action; a purely local playlist has no remote prerequisite. Reading a link's current name must not import content against its configured direction. Serialize Cantaro-initiated rename operations per playlist and invalidate the prepared confirmation if Cantaro observes another name change before submission. This reduces stale-state disagreements but cannot lock provider applications or make reads and writes across providers atomic. If refreshed platform names differ, resolve them in the existing rename confirmation instead of introducing a separate conflict workflow. Record provider write failures as pending work without claiming that all copies were renamed.

Most apparent add/remove conflicts need no prompt. If the common baseline contains A, B, and C, YouTube removes B while Spotify adds D, the result is A, C, and D. Spotify's unchanged B is not a request to re-add it. If a user removes and re-adds an item between daily reads and its final membership and order are unchanged, a snapshot comparison cannot see those intermediate actions and need not invent a conflict. A concrete ordering disagreement is moving B from the middle to the beginning on YouTube and to the end on Spotify before the next read. Both requested placements cannot be retained in one order. That requires an ordering choice, not a new track-matching workflow.

## Implementation order and acceptance checks

| Step | Work | Acceptance condition |
| --- | --- | --- |
| 1 | Preserve link identity and support exclusive attachment with direction and initial-content choices | Reconnect and dev-to-production handover reuse the intended remote playlists; another canonical playlist cannot claim an existing link |
| 2 | Store per-link baselines and canonical revisions, then reconcile and durably propagate changes | Independent changes are preserved; unresolved items and incomplete reads are not treated as deletions |
| 3 | Extend existing resolution with automatic destination lookup and partial sync | Resolved items reach the counterpart immediately; unresolved items remain in Cantaro and later matches propagate without user intervention |
| 4 | Route Cantaro edits and provider imports through the same coordinator; implement lifecycle choices, rename approval and duplicate setting | Allowed changes queue for sync; disconnect/deletion affects only the selected copies; repeated tracks follow the playlist setting |
| 5 | Enable daily scheduling and per-platform Sync now through that coordinator | A remote addition appears on the other platform at the next successful daily run; forcing one link runs it sooner without an unconditional overwrite |

These are implementation dependencies, not separate manual user workflows. Automatic scheduling and downstream propagation are part of the target feature. Baselines and partial-sync accounting must be ready before unattended writes are enabled.

The user identified the obsolete Løb as disposable development data and requested deletion. Deleted `5234c1ed-a03b-4f68-8955-ee97b398cff3` and its 31 membership rows in a guarded database transaction. Verified beforehand that it had no provider links and that every entry remained at the same position in the linked playlist. Verified afterward that exactly one Løb remains, `81dbb863-9352-43a5-ab1b-57a026c5a3b9`, with 32 entries and its YouTube mapping. Shared tracks and observations were retained. No archive, alias or recovery migration was added for this dev cleanup. Other playlists were untouched.

Additional integration checks should cover account switching, disconnecting one of several linked platforms, keeping/deleting remote copies during disconnect, last-platform local deletion choices, failed remote deletion, distinguishing access failure from deletion, deduplication settings, pre-rename refresh failure and recovery, a newly observed rename invalidating confirmation, rename approval/rejection without repeated prompts, independent additions/removals without conflict prompts, incompatible ordering, attaching an already-linked playlist, simultaneous attachment requests, direction and initialization choices, dev-to-production handover, partial sync with unresolved tracks, automatic lookup completion, partial provider reads, edits during a queued write, ambiguous create responses, interrupted multi-batch writes, daily-run recovery after restart, per-platform manual sync, and retry after a completed write whose response was lost.

The review and follow-up change documentation and remove the explicitly identified obsolete development playlist. The proposed automatic lookup, attachment choices, partial-sync behavior and scheduling still require implementation.
