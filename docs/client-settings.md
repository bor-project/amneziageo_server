# Client settings for one VPN profile

Open **Profile settings** on a saved AmneziaWG or Xray configuration, or on an
assigned profile of a personal device. Each setting has three choices. **Client
choice** leaves control with the device. **Recommended** supplies a default.
**Required** enforces the published value on clients that support this contract.
The device keeps its own choices separately so that it can restore them when a
requirement is lifted. Older and third-party clients can still use the ordinary
configuration. Use server-side access controls for network restrictions.

## Third-party Xray clients

A standard Xray link gives an outside client the published endpoint, transport,
security and credentials. It can connect while the server accepts those
credentials. The inbound enforces authentication and revocation. A subscription
HWID check controls file delivery. An already downloaded link remains usable
until the server disables or revokes the underlying access.

MTU, IPv6, the device routing switch and holding traffic on disconnect require
support in the client. A third-party client can ignore all four settings, even
when marked required. Apply restrictions on the server to control traffic that
reaches it. The server cannot govern packets sent directly by the device.

## Ownership and delivery

The server owns the existing configuration file. Its AWG peer, addresses and
keys or its Xray endpoint, transport, security and credentials still use their
native format and revision. Client settings travel separately in
`clientSettings`. They contain only the fields listed below. A change to these
settings keeps the configuration bytes, its revision and the download URL intact.

| Source | Location | Identity and checks |
| --- | --- | --- |
| [Independent AWG](services.md#shared-hello-endpoint) | Decrypted `features.clientSettings` | Authenticate the current peer and endpoint. The profile is `awg/<endpointId>/<clientId>` with decimal IDs. |
| [Individual Xray export](xray-hello.md) | Signed `offer.features.clientSettings` | Verify the ticket, publisher, profile, nonce and variant. The profile is the configuration GUID. An available binding can supply settings with subscriptions and server routes disabled. |
| [Native Xray subscription](subscriptions.md) | HTTPS `?format=mixed` v1, `items[].clientSettings` | Read the original trusted subscription with the same HWID. Match the configuration GUID to the suffix of `xray-<guid>` and verify the downloaded item revision. All its variants share one policy. |
| [Personal subscription](personal-subscriptions.md) | Signed v2 manifest, `items[].clientSettings` | Verify the manifest and the ready item's file. The issuer is the subscription publisher and the profile is the item GUID, including on linked servers. |

Send `X-AG-Settings: v1` on hello and on native mixed v1 GET and HEAD requests.
Older requests receive the original shape. The native mixed ETag covers the
requested representation, including changes to required flags or withdrawals.
Keep separate ETags per subscription, device and request version. Plain and
Base64 Xray views keep their existing bytes. Use the original subscription for
the native mixed view. An unrelated URL or a plain third-party link cannot
authorize an update.

The signed personal manifest includes settings for ready profiles with a saved
policy. Its version advances on settings changes even when the file is unchanged.
Authorization, device assignment and delegated-file checks run before publication.
A provider or mirror cannot assign a different issuer. A pending item carries no
settings. Adoption transfers the saved values to the personal profile and retires
the old editing path.

## Client snapshot v1

The [complete JSON example](examples/client-settings-v1.json) covers all five
sections. The snapshot key is `issuer` (publisher GUID), `profile` (string) and
`protocol` (`awg` or `xray`). GUIDs use lowercase dashed form. The positive
integer `revision` increases per profile whenever the saved sections change.
A snapshot is a complete replacement. An absent field makes no withdrawal claim.
A higher revision with `sections: []` explicitly clears the policy. A higher
revision with `required: false` releases that section and supplies a recommendation.

Each section has a unique `id`, integer `version` equal to 1, Boolean `required`,
string `value` and lowercase hex `hash`. The server orders sections by ordinal ID.

| ID | Values | Scope |
| --- | --- | --- |
| `mtu` | `auto` or decimal `1280` to `1500` | Both |
| `ipv6` | `auto`, `on`, `off` | Both |
| `routing` | `1` or `0` | Both. The [route data](profile-routes.md) have a separate revision. |
| `hold` | `1` or `0` | Both. Only `1` can be required. |
| `inbound` | `0` | AWG only. The publisher may disable inbound access. |

Compute SHA-256 over four UTF-8 fields separated by one LF each. In order they
are the ID, decimal version, required flag (`1` or `0`) and value. Omit a BOM
and trailing newline. For example, `mtu\n1\n0\n1350` gives
`077703665b2dc685e4b67e58d1b92b195b820ef10e38fc1efe5915c17defceed`.
Identities, revision, timestamps and credentials do not enter this digest.
Authenticate the source before verifying the digest and applying any change.
Keep the last verified state on a stale revision, a failed check or an outage.

## Panel API

`GET` and `PUT /api/personal/profile-settings/{kind}/{id}` require the client
management permission. Use `awg` with the peer ID, `xray` with the managed
configuration GUID or `personal` with the assigned profile GUID. A fresh row
returns revision zero with an empty array and publishes no policy.

Send the complete desired array and the last read revision in a PUT body.

```json
{"revision":0,"sections":[{"id":"mtu","required":false,"value":"1350"}]}
```

The server validates the entire request, computes section versions and hashes
and advances the revision once. An identical update preserves the revision.
A concurrent write with an outdated revision returns HTTP 409. Reload the
profile and review the current values before retrying.
