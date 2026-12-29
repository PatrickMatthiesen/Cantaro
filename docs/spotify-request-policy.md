# Spotify requests and retries

Reviewed against Spotify's official documentation on 26 September 2026.

Spotify's [rate-limit guidance](https://developer.spotify.com/documentation/web-api/concepts/rate-limits)
describes an app-wide rolling 30-second window and a `Retry-After` header in seconds.
The window is not the cooldown duration. Cantaro must honor the full supplied delay,
including a delay of several hours. Spotify does not publish a fixed request budget
that makes any particular batch size safe.

[Development quotas](https://developer.spotify.com/documentation/web-api/concepts/quota-modes)
are separate from rate limits. Endpoint groups share quota buckets, and a quota response
has `error.reason = "QUOTA_EXCEEDED"`. Spotify's
[July 2026 update](https://developer.spotify.com/blog/2026-07-23-web-api-quota-updates)
says development apps under the same developer account share a quota even if their
client IDs differ. Cantaro preserves this reason instead of classifying every 429 as
an ordinary rate limit.

## Request policy

- Every Spotify Web API read and mutation checks a database-backed gate before sending.
  The gate shares request pacing and cooldown deadlines across API instances using the
  same Cantaro database. A restart does not reset either deadline.
- A response can extend a cooldown but cannot shorten a later deadline already recorded.
  Active cooldowns defer work immediately; HTTP requests do not sleep for hours.
- The initial upgrade carries forward the latest existing Spotify playlist cooldown.
  It cannot recover the original quota reason if the previous code discarded it.
- Requests start at least one second apart by default. This configurable interval is a
  conservative Cantaro setting, not a published Spotify allowance. Requests already in
  flight when a 429 arrives cannot be recalled.
- Missing, invalid, zero or expired retry headers use increasing delays. Ordinary limits
  start at 30 seconds; quota limits start at five minutes. Fallbacks double up to one hour.
  The cap applies only to Cantaro's fallback, never to Spotify's supplied delay.
- A successful request after the cooldown resets the ordinary fallback streak. Quota
  streaks survive unrelated successful requests because Spotify does not expose which
  endpoint buckets share the quota. A 24-hour quiet period resets that streak. These
  fallback intervals and the quiet period are local recovery choices, not Spotify quota
  sizes or reset schedules.
- Playlist jobs persist their retry time and matching progress. Quota and rate-limit
  deferrals do not consume the ordinary failure budget, and manual sync cannot bypass
  a provider cooldown.
- Logs record a received 429's reason, retry header, effective delay and deadline.
  They do not include access tokens, authorization headers, search queries or response bodies.
- Automatic HTTP resilience retries are disabled for this client. Playlist mutation
  recovery starts by reading the remote state, so an ambiguous response does not cause
  a blind duplicate append.

Spotify [recommends exponential backoff and respecting Retry-After](https://developer.spotify.com/documentation/web-api/tutorials/building-with-ai).
The limits above control requests, not the number of tracks in a matching batch. A track
can need several search queries. Matching batches limit job duration and retain progress;
they are not a substitute for request pacing.

OAuth token requests use `accounts.spotify.com`, separately from the Web API. They retain
bounded token retries with exponential fallback and honor seconds or HTTP-date retry
headers. A Web API cooldown does not prevent reconnecting an account.

## Avoiding repeated requests

- Destination matching validates the linked account locally. It no longer requests
  `/me` for every track. Playlist operations reuse a profile validation within their
  service scope only while the user, account, external identity and token stay the same.
- Catalogue search evaluates candidates after each query and stops once the shared
  matching engine accepts a recording and the source interpretation is unambiguous.
  Conflicting artist/title interpretations still require their alternative searches.
- If no eligible result reaches the automatic match threshold, Cantaro can try
  the title alone, then one shorter title with the primary artist. The shorter
  query omits a trailing credit, live venue, remix label or theme description.
  Cantaro still scores the results against the original credits and version.
  It keeps earlier candidates and skips duplicate queries.
- If Spotify previously reported a track as unavailable, a search result alone
  cannot restore it. Cantaro can verify the track again by its Spotify ID.
- Playlist matching checks the winning Spotify ID against entries already on the
  linked playlist and choices saved during earlier batches. If a different
  recording already uses the ID, Cantaro leaves the new entry unresolved. It
  does not assign that ID to a new recording or promote a weaker candidate.
- Successful application-token catalogue queries are stored in the database by exact
  query and result limit. Workers and playlists reuse those results for seven days,
  or one day for an empty result. Known accepted track identities remain durable and
  are checked before searching. User-token searches are excluded because their results
  can depend on the user's market.
- Cantaro checks cached search results against the current catalog. If a positive
  result needs fresh verification, Cantaro repeats the search once under the
  query lock. A cached empty response stays valid until its own expiry.
  Optional artist enrichment follows the policy below. Failed track-search requests
  and quota responses are never stored as empty results. Each successful query
  is saved separately, including when a later query fails or the job is cancelled after
  its response. Expired cache rows are pruned on cache misses at most hourly per process.
- Concurrent identical queries are coalesced within an API process. Completed results
  are shared through the database across processes; simultaneous first requests from
  separate processes can still both reach Spotify. The global request gate still applies.
- Each linked Spotify playlist can refresh up to eight expired recording matches
  per sync lease. Repeated playlist reads share the same limit. A receipt for an
  entry deleted in Cantaro can trigger independent catalog verification when the
  same Spotify occurrence is still present. The receipt grants no permission to
  retain that deleted entry or export it.
- If eight checks succeed and eligible work remains, Cantaro schedules another
  pass in five minutes. When the read can acknowledge the remaining entries,
  this continues on the Spotify link. When deleted entries prevent the read from
  completing, the scheduled run finishes its selected reads before merging or
  writing. A failed check stops further catalog lookups for the link and does
  not schedule this continuation. Cantaro skips Spotify writes while verification
  is pending because a replacement could change the unverified entries.
- Unchanged playlists reuse their final freshness read. A write or rename still requires
  a separate verification read.
- After Spotify acknowledges the final request, a read can still pair the old
  playlist version with the updated items. Cantaro checks again after 1, 5, 15
  and 30 seconds, stopping as soon as the change is verified. These checks use
  the usual request gate and never resend the change. A complete read matching
  the acknowledged final batch can finish confirmation without a second read
  when no search, edit or rename remains.

The settings bind from `Spotify:RequestGate`. The defaults are:

```json
{
  "RequestInterval": "00:00:01",
  "MissingRetryAfterBaseDelay": "00:00:30",
  "QuotaMissingRetryAfterBaseDelay": "00:05:00",
  "MissingRetryAfterMaxDelay": "01:00:00",
  "BackoffResetQuietPeriod": "1.00:00:00"
}
```

## Optional artist metadata

Track and playlist responses contain
[SimplifiedArtistObject credits](https://developer.spotify.com/documentation/web-api/reference/get-playlists-items),
which omit artist images. Playlist reads, imports and sync use the supplied
credits directly. They preserve artist IDs, names, credit order and album art.
Sync still checks the account, reads all pages and verifies the playlist revision.
Artist image requests would delay these operations and the private observation
store discards the images.

Search results can enrich artist credits using
[Get Artist](https://developer.spotify.com/documentation/web-api/reference/get-an-artist)
(`GET /v1/artists/{id}`). Spotify's
[February 2026 changes](https://developer.spotify.com/documentation/web-api/references/changes/february-2026)
removed the several-artists endpoint for affected development-mode apps.

- Required track queries finish before optional lookups.
  Enrichment preserves credited names, order, roles and the
  original credit metadata. Full-artist data applies only when its ID matches.
- An enrichment operation looks up at most 50 distinct artist IDs.
  Each lookup has a five-second
  timeout and uses the existing request gate. Duplicate IDs reuse successes and
  misses within that operation, including across pages and matching queries.
- Missing artists or images leave artwork absent. Access errors, malformed responses,
  transport problems and timeouts stop further optional requests in the operation.
  Caller cancellation still propagates. Album images never become artist artwork.
- A lookup's 429 records the normal shared cooldown. Enrichment then stops and returns
  the completed track reads. Cached matching results skip enrichment and token
  acquisition during an active cooldown. Subsequent required Spotify calls still
  obey that cooldown.
- The catalogue cache stores track credits before enrichment. Artist lookup
  failures stay local to the operation, apart from the shared cooldown above.

## Deployment boundary

The database gate coordinates instances sharing one database. Separate development and
production databases cannot observe each other's cooldowns, even if Spotify counts their
traffic against the same developer quota. Use a shared coordination store before running
independent installations against a shared quota with an expectation of global pacing.
