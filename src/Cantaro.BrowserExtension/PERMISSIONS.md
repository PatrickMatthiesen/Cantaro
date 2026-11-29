# Browser extension permissions

Cantaro requests only the browser capabilities needed for the enabled integrations.

| Permission | Why it is needed |
| --- | --- |
| `storage` | Stores versioned settings, local consent choices, the persistent refresh session, session-only access credentials, and temporary tracking preferences. Local storage is restricted to trusted extension contexts. |
| `identity` | Runs the browser extension OAuth/PKCE sign-in flow against the configured Cantaro server. |
| `scripting` | Registers the YouTube lyrics content script after the user grants access to YouTube and YouTube Music. |

The install-time host permission covers the configured Cantaro API. A static
content script matches Crunchyroll pages for rendered episode URLs and watch
progress. YouTube and YouTube Music host access is optional. Cantaro requests
both origins when the user enables YouTube lyrics and removes them when the
user disables the feature, revokes consent, or signs out. Direct LRCLIB searches
use the provider's CORS-enabled HTTPS endpoint without a browser host permission.

The broad optional HTTPS pattern lets the settings UI ask for the exact
self-hosted Cantaro origin entered by the user. Cantaro removes the previous
optional origin when the configured instance changes. Runtime-configured
instances must use HTTPS. The development build includes its configured local
Cantaro origin.

Cantaro does not use Crunchyroll credentials or cookies, call private Crunchyroll APIs, crawl hidden seasons, download media, or reload provider tabs. Content scripts only inspect the rendered page in the tab where they run, and only after the user has accepted the relevant consent choice and is signed in. Before that gate, after sign-out, or after revocation, they remain inactive and do not capture, queue, or transmit page data.

## Collection controls

The first-use consent screen explains the page data read, the purpose for
reading it, the configured Cantaro server that receives it, and links to the
[Privacy Policy](../../PRIVACY.md). Collection is off until the user makes an
affirmative choice. Media watch tracking and catalog collection are separate
choices. A versioned consent record is stored locally so a material change can
require renewed consent. Revoking a choice stops new collection immediately.

Music library and playlist features use the signed-in popup and account
integration. Opening a library song's lyrics requests them from the configured
Cantaro server, which can look them up through LRCLIB. The separate YouTube lyrics option reads
the active video's ID after the user enables it and signs in, then matches
that ID against the user's existing Cantaro library. The extension sends the
matched song's title and artist directly to LRCLIB. It does
not automatically send YouTube page titles, descriptions, ad text, full URLs, or browsing
history to Cantaro or LRCLIB. YouTube access is limited to those two video
sites.

After lyrics consent, the YouTube page title can prefill editable manual search fields locally. The user can search by title alone or add an artist. Entered terms go directly to LRCLIB only when the user submits the search; they do not go to Cantaro.
