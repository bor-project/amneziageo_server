# Xray hello

The AmneziaGeo panel adds `ag-hello` to an individual Xray link exported over HTTPS. The ticket
identifies the issuer even when subscription delivery is disabled. If the signed link exceeds QR
capacity, copy the complete link as text. Keep the ticket when creating a
[direction to a paired server](outbounds.md#xray-directions).

A standard link without a ticket provides a standalone profile. A separately entered subscription
URL remains the user's selected source. The [subscription formats](subscriptions.md#subscription-formats)
carry the connection profiles. Obtain a signed individual link from the issuer's HTTPS panel.

[Personal mixed v2](personal-subscriptions.md) normally delivers Xray profiles without a ticket.
Profiles with [connection access](connection-access.md) enabled can include a signed ticket
for that profile. Importing it alone grants no subscription or mirror access.

## Shared endpoint and installation identity

[AmneziaWG and Xray](services.md#shared-hello-endpoint) use `POST /api/hello`. New Xray tickets
carry the full HTTPS address with the panel prefix. Always send the request to that exact address.
Tickets exported with the earlier `/api/xray/hello` path remain valid on that path. Replacing the
path on either type of ticket gives HTTP 404. Use JSON with `ticket` and `nonce` only. Mixing a
ticket with `key`, `time`, `proof` or `says` gives HTTP 400.

Use one stable `X-Hwid` header for the hello, subscription, conditional requests and individual files
from this publisher. The [device policy](subscriptions.md#device-and-address-limits) is checked after
ticket verification. The first accepted request can register the installation. A repeated request for
the same installation reuses its slot. A missing or malformed header or an exhausted limit produces a
signed `unpublished` for a device-restricted profile. Keep the local profile and any manually entered
subscription URL. The server checks the requested binding before reading the rest of the set.

For an accepted request, the subscription revision covers the exact Base64 response body of the
`format=xray` view for this device. It is the first 32 lowercase hexadecimal characters of the
SHA-256 digest of its UTF-8 bytes. The `configurationRevision` is the full lowercase SHA-256 digest
of the selected member's original links joined by LF without a trailing newline. Both use the allowed
address variants. Mirrors that cannot enforce a device limit are omitted for a restricted binding.

## Profile binding

`ag-hello` is Base64url without padding of a JSON envelope with `senderId`, `payload` and `signature`. This is the existing federation signed-document format. `payload` is Base64url of the UTF-8 JSON bytes. `signature` is ECDSA P-256 with SHA-256 in IEEE P1363 format, encoded as Base64url. Verify those bytes directly with the DER SubjectPublicKeyInfo in `signingKey` from the ticket payload.

The ticket purpose is `xray-hello-ticket-v1`. Its signed fields include the HTTPS `address`, publisher key,
inbound `node`, stable binding `profile`, scoped `subscription` and the `fingerprint` of the exported variant.
The ticket also carries a credential version marker so the server can withdraw an old export if its
account or subscription changes. One account may use several protocols. Each inbound binding has a
separate profile ID, shared by its address variants.

Compute the fingerprint as lowercase SHA-256 of the UTF-8 bytes of the original unsigned link.

| Profile | How to recover the fingerprint input |
|---|---|
| VLESS or Trojan | Remove the final `ag-hello` query item and its separator, then remove the display-name fragment beginning with `#`. Keep the original query order and escaping. |
| VMess v2 | Decode the Base64 payload of `vmess://`. Remove the `ag-hello` string property, keep `ps` and the remaining fields in their original order, and reproduce the compact UTF-8 JSON with the issuer's escaping. Base64-encode it again and include the `vmess://` prefix. |

The panel serializes the VMess payload with the default `System.Text.Json` encoder. Reordering
fields or changing escaping can change the fingerprint. Preserve the original exported link.

Verify the fingerprint before following the ticket address. The imported link establishes the initial trust in the issuer and public key. Send the original envelope as `ticket` and a fresh 16-byte Base64url `nonce` as JSON in an HTTPS POST to `address`. Apply normal HTTPS certificate validation and disable redirects. Treat the signed ticket and any returned access passes as credentials.

The response uses the same signed envelope. Require the anchored issuer and key, purpose `xray-hello-response-v1`, a matching `node`, `profile`, `subscription`, imported variant `fingerprint` and request `nonce`. Accept an `issuedAt` within three minutes of the local clock. The `revision` is the response's snapshot time in Unix milliseconds. Keep the highest verified revision per issuer, node and profile. Ignore older revisions and responses to superseded requests. The subscription and member also carry content revisions for refresh decisions.

| Result | Client handling |
|---|---|
| Signed `offered` | Read `offer` using the existing ServerOffer feature format. Bind the imported profile to `xrayProfile.member` under the publisher-scoped subscription ID. Keep one local profile across repeated imports, alternate addresses and mirrors. |
| Signed `unpublished` | Clear the live offer for this profile and keep the standalone connection. |
| Signed `revoked` | Withdraw this binding's offer and authorized sources. A fresh export is required for a changed binding. |
| Missing parameter or unsigned HTTP 404 | Keep the standalone link or the user-entered subscription URL. |
| Timeout, TLS failure, HTTP 503 or invalid signature | Keep the last accepted state and retry after a transient failure. |

`xrayProfile.variants` lists the current connection fingerprints. Two transports at the same host have different fingerprints. The member ID remains stable when its address changes. AmneziaWG continues to use its existing endpoint and ServerOffer features.

## Services and policy

Send `X-AG-Settings: v1` to request [per-profile client settings](client-settings.md).
The signed response can carry them even when subscriptions and server routes are
disabled. A native HTTPS subscription can also provide them in its mixed index.

The authenticated offer uses the existing `subscription`, `sources`, `updates`, `presets` and `dns` feature shapes. The subscription URL uses the Xray view. `xraySources` lists any permitted mirrors. DNS values and preset defaults are recommendations. `presets.only` and each preset's `readOnly` field carry the existing mandatory routing semantics. Apply them only to the bound profile and retain the user's local choices separately.

An operator can assign an existing template with `XrayHello:Profiles:<binding-guid>:TemplateId` in server configuration. Use the template ID from the panel, or `0` for the configured default template. Xray offers use that template's presets and DNS choices for explicit resolvers or network DNS. With an inherited DNS choice, the server's published DNS settings apply. AWG tunnel-specific resolver addresses stay with their respective AWG offers.

## Mirrors

The issuer offers mirrors with a current federation link, permission to publish to clients, and an active grant covering this Xray binding or its subscription. Each entry supplies the mirror HTTPS address and key, role, view, expiry and issuer-signed `pass`. Store the pass under the same publisher, node, profile and subscription.

Send the envelope as `pass` and a fresh `nonce` to the mirror's HTTPS source route. Use the key anchored in the issuer's verified offer to check the signed `xray-hello-source-response-v1` response. Match issuer, server, link, role, node, profile, subscription, view and nonce. Check the pass expiry and response age. Reject a replica revision lower than the last verified revision from the same link and view. A full subscription mirror supplies the ordered Xray members and their stable IDs. A full configuration mirror supplies the selected Xray member. A public mirror supplies only the selected binding's host, port, transport, security and expiry. All use the original subscription identity.

Use mirrors as sources for an existing profile. Unavailable, expired or withdrawn mirror data can be skipped while other authorized sources remain available. Release updates, subscription delivery and VPN route selection have separate roles.

## Server routes

See [server routes for a profile](profile-routes.md) for delivery modes, DNS, version checks and refresh.
