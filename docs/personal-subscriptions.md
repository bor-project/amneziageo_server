# Personal subscriptions · mixed v2

Each owner has one subscription path. Each prepared device has its own invitation token
and signed snapshot. Existing [subscription formats](subscriptions.md#subscription-formats)
retain their URLs and response formats unless the administrator explicitly assigns a profile
to a device. The personal route uses the configured subscription prefix and existing listeners.

## Invitation and request

The internal panel service `PersonalSubscriptionLinks.InvitationAsync` returns the following shape for
an approved device of an enabled owner with a published subscription and a valid server certificate.

```text
https://publisher.example/sub/personal/<subscription>?format=mixed#ag2.<issuer>.<signingKey>.<token>
```

The two IDs are UUIDs in D format. The signing key is Base64url-encoded DER SubjectPublicKeyInfo.
The device token is 32 random bytes encoded as lowercase hex. The agent imports the fragment into protected
storage and removes it before the HTTP request. Keep the entire invitation out of telemetry, browser
logs, exported profiles and diagnostics. The [personal client panel](personal-panel.md) requests the
invitation only when an administrator asks to copy the link.

Require HTTPS and normal certificate validation. Disable redirects. The path below uses the default
prefix `/sub/`. Include `?format=mixed` on every request. Send each header once.

| Header | Value |
|---|---|
| `Authorization` | `Bearer <token>` |
| `X-Hwid` | The same stable device identity used for hello |
| `X-AmneziaGeo-Installation` | Independent random 32-byte installation key in lowercase hex, stored locally |
| `X-AmneziaGeo-Device-Name` | On explicit enrollment only, Base64url without padding of the UTF-8 display name, up to 128 characters |

Only an index GET with a display name can bind a prepared device. Retain the device UUID
from the verified reply and omit the name on refresh. The administrator chooses the stored
device name. A changed HWID or installation key cannot replace the original binding. Reusing the
invitation on another installation returns 404. The panel checks the device limit when reserving
a slot. An owner token from a previous release can refresh an existing installation with its
original proof. See [device access](personal-device-access.md) for admission rules.

| Request under `/sub/personal/<subscription>` | Result |
|---|---|
| `GET /usage?format=mixed` | Signed usage for this device and a subscription total. Requires an approved binding. |
| `GET ?format=mixed` | Signed complete index, or 304 for a matching `If-None-Match` |
| `HEAD ?format=mixed` | Current ETag, no body. A single quoted ETag in `If-None-Match` waits up to 25 seconds for a change |
| `GET` or `HEAD` on the item's `url` | Current file or its headers after checking the device, permission, binding, generation and file digest |
| `GET /<profile>/<generation>/<route-revision>/routes?format=mixed` | Current [server routes](profile-routes.md) for the authorized item and revision |
| `GET /<profile>/<generation>/<catalog-revision>/catalog?format=mixed` | Shared routing catalog under the same device authorization and an eligible profile |
| `POST /applied?format=mixed` | Empty body. Send the quoted index ETag in `If-Match` and the decimal applied version in `X-AmneziaGeo-Version`. A successful report returns 204 |

## Traffic usage

Request usage with the same bearer token, hardware ID and installation key as the index.
Only an approved device can read it. An unknown or revoked binding receives 404.
A read cannot create an installation. Refresh usage independently of the index ETag.
Both counters can change while the profile list stays unchanged.

Verify the envelope with the publisher key, then match the payload purpose
`personal-usage-v1`, issuer, subscription, device and version against the approved index.
`total` covers the subscription. `current` covers the requesting device. Both include archived
traffic. `profiles` lists measured active profiles of this device by ID. Upload and download
are cumulative bytes from the device perspective. History can exceed the sum of current
profiles after a withdrawal. The oldest known sample time is `asOfUtc` and can be null.
`complete` is false while measurements are missing or stale. Keep the date when displaying
cached data, discard the snapshot on revocation and ignore responses for an earlier binding.

## Signed index

The outer JSON uses the existing federation envelope `senderId`, `payload`, `signature`.
Decode the payload from Base64url and verify its original bytes with the pinned invitation key.
The signature uses ECDSA P-256, SHA-256 and IEEE P1363 fixed-field concatenation, encoded as Base64url.
Check the envelope sender, payload issuer, key and subscription against the invitation. Check the
device against the binding saved on first registration. Each device has its own increasing version.
Reject a lower version or different data at the same version. Keep the last verified index and the
last fully applied version separately.

The JSON below illustrates the decoded payload. Placeholders stand for UUIDs, digests and key bytes.

```json
{
  "purpose": "personal-subscription-v2",
  "format": 2,
  "issuer": "<publisher-id>",
  "signingKey": "<public-key>",
  "subscription": "<subscription-id>",
  "device": "<device-id>",
  "version": 7,
  "state": "allowed",
  "title": "Office",
  "mirrors": ["https://alias.example/sub/personal/<subscription-id>?format=mixed"],
  "items": [
    {
      "id": "<profile-id>",
      "server": "<server-id>",
      "protocol": "xray",
      "generation": 3,
      "order": 0,
      "priority": 0,
      "state": "ready",
      "name": "Office",
      "revision": "<sha256>",
      "url": "/sub/personal/<subscription-id>/<profile-id>/3/<sha256>?format=mixed"
    }
  ],
  "revoked": [{"id": "<retired-id>", "generation": 2}]
}
```

- The index ETag is the quoted first 32 lowercase hex digits of SHA-256 of the UTF-8 envelope.
  The publisher persists the content digest, version and signature together. The same content
  produces the same envelope on retries. Enrollment, publication and confirmation use a transaction.
- `pending` at the top level means an earlier installation awaits approval. `unpublished` pauses delivery.
  Neither state grants files. `blocked` disables the owner and `revoked` withdraws this device.
  Process explicit withdrawals even when downloads are unavailable.
- Each item has a stable ID. A lower order comes first. Priority 0 means primary, positive priorities
  indicate ordered backups and null means neutral. Respect local priority overrides.
- A ready item can carry a signed `legacyMember` when the administrator assigned an existing
  profile. It is the previous decimal AmneziaWG member ID or `xray-<configuration-uuid>`.
  Verify the issuer, device, server, protocol and VPN credentials before matching an existing
  card. Keep its local settings. A matching name or address alone is insufficient.
- A server-side profile rename updates `name` and the index version. The profile ID, generation
  and file digest remain stable. Preserve any local display name override.
- A `pending` item has no file. Keep the previous working version subject to explicit revocations.
  When reapproval overlaps cleanup, a withdrawal through the previous generation and a pending
  replacement with a greater generation may share a profile ID.
- A withdrawal invalidates access through the specified generation. Process it before downloading
  replacements. Missing items and transport failures alone never establish revocation.
- Accept only a path under the same personal subscription on the publisher or a verified alias.
  Compare SHA-256 of the original file bytes to the signed 64-digit lowercase `revision`.
  File ETags quote the full revision. An AWG file contains one configuration link. An Xray file
  contains ordered connection variants of one inbound, separated by LF. Variants share one card.
- The signed mirror list includes the publisher’s configured subscription domains with valid certificates,
  including the primary domain. Clients deduplicate the invitation URL. A promoted alias remains
  available for downloads and confirmations when the original domain stops serving the index.
  Refresh that list on each verified response. A peer in the federation, an arbitrary redirect target
  or a role in a legacy replica catalog grants no permission to receive installation secrets.
- [Linked servers](personal-federation.md) can provision profiles under explicit interface grants.
  Their files use the same publisher paths and device checks. An unavailable provider leaves
  only its affected items pending.
- Personal AWG hello returns profile-specific settings with no group link or replica grants.
  Personal Xray links with [connection access](connection-access.md) enabled carry a ticket
  limited to that profile. Other personal Xray links omit it. Standalone profiles and previously issued
  independent subscriptions retain their existing hello behavior until an explicit assignment.

## Retries and confirmations

Retry unfinished files even after a 304. Report a version only after every ready item and withdrawal
has been applied, with no pending items. Repeating a current report succeeds. The server checks
the current index again at confirmation. Confirmation records the agent's report, independently
of the last contact time.

| HTTP status | Agent action |
|---|---|
| 404 | Check the publisher and installation binding. Do not infer revocation |
| 409 | The version cannot be confirmed yet |
| 412 | Fetch a fresh index before retrying an obsolete file or report |
| 429 or 503 | Keep verified data and retry later |

Run the server tests matching `PersonalAccessTests`, `PersonalAwgFeedTests`, `PersonalXrayFeedTests`,
`PersonalAwgHello`, `PersonalXrayHello` and `PersonalSubscriptionMigrationTests`. The real HTTPS
test uses a loopback listener and a temporary trusted certificate authority.

## Shared routing catalog

The optional signed `routingCatalog` stamp has a state, revision and update time.
A `ready` stamp refers to one catalog of `presets.lists`, `presets.only` and
`sources.items` shared by authorized profiles. Verify the response digest before use.
Reuse the validated catalog for an unchanged revision. If a body is missing, retry
the download before acknowledging the version. An absent stamp preserves existing
data. An explicit `removed` stamp withdraws the catalog. Revocation or a blocked
device removes access to the prior downloads.

For a personal [Happ export](subscriptions.md#happ-export), select Xray alone
in **Device link** and choose **Happ** or **Happ JSON**. Use the generated link.
Keep the device ticket private. The Xray export follows the approved device scope
and requires the configured identity checks.

## Client settings

See [per-profile client settings](client-settings.md) for recommendations, requirements, revisions and withdrawals.

## Server routes

See [server routes for a profile](profile-routes.md) for delivery modes, DNS, version checks and refresh.
