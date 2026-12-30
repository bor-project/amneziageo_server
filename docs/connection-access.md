# Connection access

Open **Connection access** on a saved template or on a local AWG or Xray profile.
Both options start off. Each profile can inherit or override each option independently.

| Bind to device | AmneziaGeo only | Admission |
| --- | --- | --- |
| Off | Off | Keep the existing subscription, account and tunnel rules. |
| On | Off | Require a valid device ID. Register the first accepted ID. Reject a different ID. |
| Off | On | Require AmneziaGeo metadata. Keep the profile available to multiple installations. |
| On | On | Check the client first, then register or compare the device ID. |

Select **Unbind** and confirm to clear the device registration and revoke its running
credential. The next accepted request can register another installation. A device in a
[personal subscription](personal-device-access.md) still needs its own invitation and
approval. Unbinding one profile preserves the other profiles, quotas and account history.
The server that owns the tunnel must enforce the policy. A local template cannot enforce
these options on an external server. Remove external assignments and wait for revocation
before enabling the options on their template. Restricted AWG profiles do not issue
legacy linked VPN transport credentials.

## When registration happens

AmneziaGeo asks the shared [hello endpoint](services.md#shared-hello-endpoint) for access
before starting the tunnel. A background hello, an import or a subscription refresh by
AmneziaGeo can discover the flags without claiming the device. Refresh old Xray profiles
from the issuing panel if they lack a signed ticket.

- AWG uses the authenticated, encrypted `says` fields `connect: true`, `client: "AmneziaGeo"`
  and, when needed, `hwid`. The client may retry with its installation ID after
  `device-id-required`.
- [Xray hello](xray-hello.md) keeps the signed ticket and nonce. Send
  `X-AmneziaGeo-Client: 1` and `X-AmneziaGeo-Connect: 1` with the installation's `X-Hwid`.
  Verify the signed response and the selected profile before applying a credential.
- For Happ use the Xray HTTPS subscription with HWID transmission enabled. The first
  eligible download with `X-Hwid` registers the device. The client can reuse the downloaded
  link between refreshes. The server cannot observe each local start in Happ. Missing or
  different IDs exclude protected profiles. Enabling **AmneziaGeo only** also excludes Happ.
  Before unbinding, turn off automatic subscription refresh on the old installation so it
  cannot register again before the replacement.

An existing Xray HWID limit still applies across the account. The same ID on several
inbounds uses one slot. Unbinding one profile keeps the slot while another profile is
still bound to it.

## Panel API

The client management permission is required for `/api/personal/profile-access/{kind}/{id}`.
Use `template` with a template ID or `default`, `awg` with a peer ID, `xray` with a binding ID,
or `personal` with an assigned profile ID.

- GET returns the settings and their revision in `stamp`. A profile can pass its last
  `stamp` as `after` to wait up to 25 seconds for changes.
- PUT submits `stamp`, `bindDevice` and `amneziaGeoOnly`. Either profile flag may be
  `null` to inherit that value. A template requires both booleans.
- POST to the same path with `/unbind` appended and the current `stamp` revokes the
  binding. Reload after a conflict. If applying a change fails, check `pending` and
  retry from the panel.

## Hello response

The hello feature `admission` carries `bindDevice` and `amneziaGeoOnly`. A successful
restricted connect returns `credential`. A refusal returns `error` with
`device-id-required`, `device-mismatch`, `amneziageo-required` or `access-unavailable`.
Keep the source profile intact. Never log the credential or put it in a cached offer.

## Enforcement and limits

A protected AWG peer uses a separate preshared key. A protected Xray inbound uses a
separate credential for its profile. The original static export cannot authenticate
while the restriction is enabled. Reapplying Xray credentials can restart the managed
core and interrupt other sessions on it. Foreign clients using an old static file can
observe a connection failure without the detailed message available through hello.

IDs identify installations. Headers and client metadata are self-reported. They do
not attest the application binary or physical hardware. A copied active credential can
work until revoked. Keep subscription URLs and downloaded profiles private. Reinstalling
a client may change its ID and require the administrator to unbind the previous installation.
