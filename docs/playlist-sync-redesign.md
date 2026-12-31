# Playlist sync recovery

Cantaro stores what each platform reported separately from the recording matches it trusts and the changes it has verified. A complete playlist can contain songs that are still unknown, repeated, unavailable or disputed.

## What the owner sees

A Spotify playlist can contain the same track ID as before while Spotify's current catalog associates it with a different recording. A YouTube video can match a recording that already has another Cantaro entry. Both cases used to stop a whole read. Retrying with the same evidence produced the same error.

On a two-way sync of both services, Cantaro can combine two local entries when the verified Spotify ID now points to the recording already present on YouTube. Both entries must have unique, consistent membership in the previous and current reads. The recordings must agree on ISRC and version, and the old recording must have no remaining verified source. Manual decisions, conflicting evidence, unfinished writes and playlists that allow duplicates prevent automatic consolidation.

The YouTube entry takes the old Spotify entry's position in Cantaro. Each platform keeps its own item and order. The transaction updates membership and the expected local order together so the next sync does not interpret this change as a request to move a video. A single-service retry cannot confirm both copies. When Spotify resumes after a quota delay with unresolved recording conflicts, automatic sync schedules a joint check that respects both retry deadlines. With automatic sync disabled, use **Sync all** once both services can be read. If version tags differ, the comparison shows each entry's tags. "No version tag" means Cantaro has no classification for that entry.

**Compare matches** shows both recordings, their positions and a link to the platform item. **Keep saved match** confirms the existing Spotify association for this playlist. **Keep separate** keeps both YouTube entries. Either choice clears the corresponding review until the evidence changes. **Undo** reopens it. These choices leave the shared catalog alone. Ordinary unmatched songs have a separate review list.

Cantaro can add, move and remove unrelated songs while a recording is under review. It leaves disputed occurrences, repeated songs it cannot distinguish and unavailable items alone. Their displayed positions can change when other songs move around them. **Checked** shows when Cantaro read the platform. The count includes unavailable items.

**Sync all** queues the existing linked copies. **Sync now** queues one service. Both requests wake the scheduler after saving the work. If one service is cooling down, another can proceed. Turning off automatic sync pauses further automatic batches. A manual request can still finish its own batches. If a request ends with no scheduled retry, **Retry sync** checks for unfinished changes before sending anything else.

**Compare song order** shows differences in the relative order of songs that Cantaro can identify on both playlists. Each side shows its actual positions. An extra song on one platform does not make all subsequent songs look reordered. A complete read can still leave some positions incomparable. Saving either order requires a comparison from a classified read. Cantaro checks both lists again before applying the choice. If either changed, it asks the owner to review the new order.

## Read the playlist

`IPlaylistSnapshotSource.CaptureAsync` fetches the ordered membership for each selected account. Spotify and YouTube can read concurrently with separate database contexts. When syncing several services, Cantaro allows five minutes to fetch the playlists and splits four minutes among the services to identify songs. This leaves at least a minute of the ten-minute run to merge completed reads, even if a catalog lookup stalls. A partial read cannot replace a complete snapshot or establish a removal. Each service keeps its own retry time.

Matching and merging run in a stable order and share the local playlist entries. Spotify loads verified recording associations in batches and checks each association's validity before using it. A match can identify a recording without making the owner's private metadata public.

YouTube reads playlist pages in order. It collects distinct video IDs across all pages and fetches their details in groups of 50 with at most four requests in flight. A changed or incomplete sequence must be read again before it can establish removals.

`PlaylistMembershipStore` publishes a complete generation under the current link and account. A fresh generation fences out an older matching pass, even when the sequence is unchanged. The tables store IDs and availability. Titles, artwork and private provider payloads stay under the existing catalog and observation rules.

| Stored state | What it establishes |
| --- | --- |
| `PlaylistSourceSnapshot` | Latest complete read of a link, account, playlist, provider revision, generation, count and whether matching ran |
| `PlaylistSourceOccurrence` | The current platform item and the last accepted item at each position. An accepted item can survive a shorter read until the merge decides whether it was removed. |
| Playlist entries and revision | Current Cantaro membership and order, including local-only songs |
| Link baseline | A version, accepted count and common account scope, plus outstanding order decisions, protected matches and deferred removals |
| `PlaylistRecordingDecision` | The owner's choice for a specific playlist entry, candidate and source occurrence |
| Matching progress | Scoped choices and evidence for destination lookup |
| Pending write | Before and target sequences, scope and verification progress for an operation that may already have reached the platform |
| `AutomaticAttempt` on a link | Whether a scheduled continuation depends on automatic sync being enabled |

Unlinking, replacing a binding or disconnecting retires its source snapshot. A missing or paused link still protects an unverified append until recovery or an explicit unlink. A new link publishes its first complete read after activation. Preview and catalog reads cannot borrow a live link's permission to isolate disputed matches.

## Match recordings

The binder requires an exact owner, account, playlist, entry and saved source before isolating a disagreement. A stable YouTube playlist item ID can identify an occurrence if its video ID agrees. Spotify provides no per-occurrence ID, so repeated IDs need consistent evidence and matching counts. An ambiguous account, reused slot or incompatible source still stops the affected read.

A held occurrence retains its previous association for membership only. That association cannot authorize a new export. During sync, Cantaro compares each saved choice with the current classified occurrences, catalog and entry identities. A matching choice clears that warning while keeping the agreed entries separate. If the evidence changes, the comparison opens again. Saving or undoing a choice uses the current comparison token. A stale action refreshes the comparison for review.

## Merge and verify changes

Each link compares its observations with its own baseline and the current Cantaro entries. Import-only and export-only settings still apply. The playlist lease serializes sync and owner edits. When a single-service sync changes the playlist and another active link accepts changes, automatic sync schedules a full read after 30 seconds. An earlier due time takes precedence and active retry delays still apply. Matching a new recording can also schedule this follow-up. Unchanged matches and reads do not create a loop.

- Recovery preserves YouTube's surviving order, local-only entries and unavailable slots. An existing order decision survives a retry. If the older baseline no longer proves whose order changed, Cantaro keeps the question open until the lists agree or the owner chooses an order.
- A repeated song survives the default deduplicated Cantaro view, including repeats added after import. Choosing Cantaro's version when attaching a playlist authorizes replacing only the repeats in the reviewed copy. Enabling duplicate tracks lets the owner manage each occurrence. Local files and unavailable Spotify items keep their earlier associations and prevent whole-list replacement. Cantaro can still append and edit identifiable songs.
- A remote removal concealed by a dispute stays attached to the original local entry. Later reads apply it only if the same entry and identity remain, the source still shows it absent and the protection has ended. Readding the song cancels the withheld removal.
- The planner pairs unambiguous platform occurrences with local entries. It protects uncertain occurrences, removes only proven deletions and retains a longest ordered subsequence when calculating moves. If a search is necessary, matching saves progress every ten lookups and on failure.
- Spotify can insert at a specific position, append up to 100 tracks, move a range of songs or remove unique songs using the checked snapshot. Verified additions take priority over optional moves. After adding songs, Cantaro plans any remaining moves against a fresh read. Consecutive moves that produce the same order as moving one range can share a request. Recovery checks the saved request boundaries, including the individual moves used by older versions.
- For a complete target that cannot use those edits, the Spotify writer can replace an unprotected list. Cantaro records each request before sending it and saves the snapshot and completed prefix after each batch. If Spotify loses a replacement or append reply, a complete read from the same account must show the exact expected prefix at a new revision before Cantaro can continue.
- YouTube adds up to 25 songs in one pass. Each insert needs its own request. Cantaro saves the returned playlist item ID and records whether it has started the next insert. Before adding songs, it compares the ordered item and video IDs across all pages. A replacement can leave both the item count and playlist metadata unchanged. For a recent read, an append skips repeat video lookups and moves or deletions only verify the affected items. Stale reads require a full check.
- A confirmed rename checks the current provider name. Reviewing a provider rename checks the account, name and revision without rematching the playlist.

Before sending a change, Cantaro checks the link, account, generation, lease, local revision and any required export evidence. It records the intended change durably. A move or removal followed by additions can share one complete verification read. If a new song still needs to move after a protected append, Cantaro schedules the placement as part of the manual sync even when automatic sync is off.

After a lost reply, Cantaro checks the confirmed changes and the one request that might have been in flight. An independent phone addition or an existing YouTube video becoming private can still leave enough evidence to confirm the operation. The next merge imports independent changes. If a slot is ambiguous, Cantaro keeps the pending operation and withholds that write. It never treats a timeout as permission to resend blindly.

A YouTube insert between existing songs records the prior playlist item IDs, its intended position and a fingerprint of the ordered items and videos. After a lost reply, one new copy at the expected position can prove the insert. If two new copies could both be the requested one, Cantaro waits for review. If YouTube accepted the change but still shows the preceding step, Cantaro checks again without sending another insert.

Before each move or removal, Cantaro saves the expected item order on both sides of the change, including any earlier insert. A lost reply can leave either order on YouTube. When someone adds songs during confirmation, Cantaro checks that the remaining items still match the saved step. The new playlist item IDs identify the additions even when the song already appears in the playlist.

## Upgrade and rollback

Apply `PersistPlaylistSyncIssueCode`, `PlaylistSourceMembership` and `PlaylistSyncDecisions` in order. The next successful merge moves legacy accepted items into the occurrence rows. PostgreSQL uses a deferrable unique constraint so moved entries can change position in one statement. Existing playlists, connections and choices can stay in place. The next complete read fills the source tables. Old generic errors cannot identify affected entries until a fresh read. Deploy the web client with the API so order choices include the comparison token. An older client cannot submit a choice without refreshing.

Run only one deployment against a set of platform playlists. For a staged rollout, disable automatic runs with `MusicPlaylistSync:AutomaticEnabled=false` and check for explicitly queued work, which can still run. Use `MusicPlaylistSync:Enabled=false` to suspend manual and scheduled sync together.

Before rolling back, suspend writes and resolve pending operations with a version that understands their checkpoints. Older workers cannot distinguish an unsent batch from a lost reply using the new request markers. After an upgrade, a legacy partial Spotify checkpoint without that evidence can require review. The downgrade reconstructs the earlier baseline JSON but loses saved recording decisions. Reversing the schema migrations alone does not reconcile remote changes.

A fresh database is optional. Import an existing playlist, attach the other copy using the combined contents preview, and check the resulting links before automatic creation runs. A reset loses local-only songs, choices and evidence of past exports. An empty database cannot establish historical removals.

## Regression coverage

`PlaylistMultiSourceSyncTests` recreates 445 entries with 13 Spotify disagreements, one YouTube collision and two unavailable videos. It exercises independent additions, interrupted reads, background matching, manual sync, scheduled propagation and lost responses. `PlaylistFreshSyncTests` covers first imports, attachment and repeated occurrences. `PlaylistAppendRecoveryTests` checks lost replies and stale generations. `BidirectionalPlaylistSyncPostgresTests` checks provider requests, stable repeated sync and database reads. The membership, retirement and provider tests cover PostgreSQL transactions, account changes and platform request behavior using isolated fixtures.
