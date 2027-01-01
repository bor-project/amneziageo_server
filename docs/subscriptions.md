# The subscriptions

A subscription is an address a client application reads its configurations from and comes back to on its own.
Clients sharing a subscription ID form one set. A person with several devices can refresh all of them
from the same address.

The [personal client panel](personal-panel.md) manages owners, interface selections and approval.
The [personal device access model](personal-device-access.md) covers separately approved
installations and their local AWG and Xray memberships.
The [personal mixed v2 contract](personal-subscriptions.md) describes the signed index,
per-device files, withdrawals, mirrors and applied-version reports.

## Rights

| Route | Right |
|---|---|
| `GET /api/subscription` | `access:write` |
| `PUT /api/subscription` | `access:write` |
| `POST /api/subscription/open` | `access:write` |
| `GET /<path>/<subscription>` | none, the name of the subscription is the secret |
| `GET`, `HEAD`, `POST` under `/<path>/personal/<subscription-id>` | [Personal device credentials and HTTPS](personal-subscriptions.md#invitation-and-request) |
| `POST`, `DELETE /<path>/<subscription>/hold` | none, the device names itself in `X-Hwid`, see [devices.md](devices.md) |
| `GET /<path>/<subscription>/<number>` | none, the subscription ID grants access to one AmneziaWG configuration, see [services.md](services.md) |
| `GET /<path>/<subscription>/xray-<UUID>` | the subscription ID and any required device header grant access to one Xray binding, see [subscription formats](#subscription-formats) |

The subscription of a client is written out only to a caller that holds `clients:write`, the same as its
private key: whoever reads a subscription takes the private keys of its clients.

## The settings

Open **Subscriptions** from the sidebar where the subscription component is installed. The settings below apply to the built-in service. `Save` takes hold at once: the panel
binds the port of the subscriptions anew and, when the host refuses it, keeps the settings it had before and
says why. `Cancel` drops what is not saved yet.

| Setting | What it does |
|---|---|
| Enabled | whether the panel hands the subscriptions out, off by default |
| Listen addresses | the addresses of the host the subscriptions bind, empty for every address |
| Listen domains | the names the subscriptions answer to, empty for any; the first one goes into the address a client is handed |
| Port | 2096 by default; the port of the panel puts the subscriptions next to it, under its certificate; a port the firewall of the host closes is named under the field, with `Open` next to it where the panel may change the firewall, `POST /api/subscription/open`, and `Open on save` for a new port, see [firewall.md](firewall.md) |
| Base path | what follows the port and goes before the path of a subscription, `/sub/` by default |
| Certificate | the chain and the key the subscriptions answer under, empty for the certificate of the panel |
| Update interval | how often a client reads the subscription again, 12 hours by default, 1 to 720 |
| Subscription name | The name sent to clients and shown on the subscription page. If left blank, the page shows the host name and the server omits the `Profile-Title` header. |

On the port of the panel the listen addresses of the subscriptions do not count, and their path may not be
`api`, `assets` or the path of the panel. A port of their own has to be let through the firewall of the host: by the
button next to the field, or item 23 of the menu, see [firewall.md](firewall.md).

With no domain of their own the subscriptions take the domain of the panel, and with neither the host the
request arrived on. Behind a reverse proxy that host is the inner one until the proxy is named in
`Web:Proxies`, see [serving.md](serving.md).

## What a subscription answers

The URL without a format selects the AmneziaWG view. For Xray links, JSON, YAML and the mixed
index, use the [subscription formats](#subscription-formats) below.

`GET /<path>/<subscription>` answers 404 when no client carries the subscription. Otherwise the body is base64
of one `vpn://` link a line: one per client that is on, holds a private key and belongs to an interface that
is on. The link is the one the configuration window of the client shows, named by the template of the panel with
the host the subscription is read at for an endpoint without an address, see [clients.md](clients.md). The
revision the services offer is taken with the host of the address they hand out, so it matches the answer the
client gets there. A subscription whose clients are all
off answers an empty body, and the client application marks their configurations gone.

| Header | Holds |
|---|---|
| `Subscription-Userinfo` | `upload` and `download`, what the clients made today; `total`, their daily limits added up, 0 when one of them has none; `expire=0` |
| `Profile-Update-Interval` | the update interval in hours |
| `Profile-Title` | the profile title as `base64:`, left out when it is empty |
| `X-AmneziaGeo-Subscription` | `1`, the format of the answer: the AmneziaGeo client adds a subscription only when its first answer carries it |
| `Cache-Control` | `no-store` |
| `Vary` | `Accept`: a browser reads the same address as a page, see below |

The traffic is the one the panel counts day by day, see [clients.md](clients.md#traffic): it starts from
nothing at midnight of the host and does not start over when a peer or the interface is laid anew.

### The page for a browser

A request that names `text/html` in `Accept`, the way a browser does, takes a page instead of the base64. An
application that does not name it reads the links as before: the AmneziaGeo client asks for `text/plain, */*`,
and `*/*` alone does not count. The page shows:

- the profile title, or the host the subscription is read at without one; the name of the subscription, how many
  configurations it holds, the update interval, and the traffic of today against the daily limits added up;
- the cards of the export of a client in the panel: one with the QR code of the address of the subscription, and
  two a configuration, the same ones the base64 carries, under its name, its endpoint, the host and the port: the
  `.conf` file and the `vpn://` link. Each card copies its text or its picture and saves it.

The page speaks Russian to a browser that asks for it and English otherwise, and follows its light or dark scheme
with the colors of the panel.
It is built with the panel as `subscription.html` in its web root; a panel built without it answers a browser
with the base64 too. The page loads nothing from anywhere: its script, its styles and the subscription ride in it,
under `Content-Security-Policy` that lets nothing else in, with `Referrer-Policy: no-referrer`. It answers on every
place the subscriptions do: their own port, the port of the panel and the port of the services of an endpoint.

## The subscription of a client

A new client takes a subscription of its own, 16 Latin letters and digits, and so does a client taken by an
import; the migration gave one to every client the panel held before. The form of the client changes it: the
same name on several clients puts them into one subscription, an empty one takes the client out of the
subscriptions, the button next to the field makes a new one. The name takes Latin letters, digits, dash and
underscore, up to 64, and the case counts.

`GET /api/clients/{id}/config` carries `subscription`, the address the client reads it at, empty while the
subscriptions are off, the client carries none or holds no private key. The configuration window draws it as a QR code next to the
file and the link.

## When something is refused

| Code | Means |
|---|---|
| `bad-port`, `bad-listen`, `bad-domain`, `bad-certificate` | as on the Server tab, see [serving.md](serving.md) |
| `certificate-*`, `certificate-key-*` | the certificate files do not load, as on the Certificates tab |
| `bad-subscription-path` | the path is empty or takes letters the rules do not |
| `subscription-path-taken` | on the port of the panel the path is one the panel answers under, or the websocket of an endpoint comes under the very same path where the subscriptions answer |
| `bad-subscription-interval` | the interval is outside 1 to 720 hours |
| `bad-subscription-title` | the title is longer than 128 characters or breaks the line |
| `subscription-port-busy` | another service holds the port |
| `subscription-failed` | the host did not serve the subscriptions for another reason, the log says which |
| `bad-client-subscription` | the subscription of a client takes letters the rules do not or is too long |

A port the host refuses at start is written down in the log, and the tab shows the reason under its buttons.

## Standalone subscription server

The standalone host serves published subscriptions from its own SQLite store. It runs with the local store and
TLS certificate. The settings above continue to apply to subscriptions served by the panel.

Use the [component installer](install.md#install-standalone-components) to install the role as a
native package or Docker service.

### Build and run

Build the package from a source checkout with .NET 10 and the web dependencies installed.

```bash
staging=$(mktemp -d)
bash deploy/publish.sh --subscriptions "$staging/amneziageo-subscriptions"
```

The resulting tarball contains a self-contained executable and the browser page. Run the host from the
extracted directory as the account that owns the subscription data.

```bash
export Subscriptions__Directory=/srv/amneziageo-subscriptions
export Subscriptions__Certificate=/etc/ssl/subscriptions/fullchain.pem
export Subscriptions__CertificateKey=/etc/ssl/subscriptions/privkey.pem
./AmneziaGeo.Server.Subscriptions.Host
```

Both TLS paths must be absolute PEM paths readable by that account. The certificate must cover the name
clients use in the subscription URL.

| Environment setting | Default and purpose |
|---|---|
| `Subscriptions__Directory` | `/var/lib/amneziageo-subscriptions`, the directory holding `subscriptions.db` |
| `Subscriptions__Listen__0` | `127.0.0.1`, the first local IP address to bind. Set `Subscriptions__Listen__1` and subsequent entries for more addresses |
| `Subscriptions__Port` | `2096`, the HTTPS port |
| `Subscriptions__Path` | `sub`, the path prefix |
| `Subscriptions__Domains__0` | Optional first accepted HTTP host. Use `Subscriptions__Domains__1` and subsequent entries for more names. An empty list accepts any host |
| `Subscriptions__UpdateHours` | `12`, the refresh interval sent to clients, from 1 to 720 hours |
| `Subscriptions__Title` | Empty. Sets the subscription title for this listener |

`GET /health` returns HTTP 204 over TLS. To receive connections from other machines, set a listen address
reachable by those clients. Use `0.0.0.0` for all IPv4 addresses or `::` for both IPv4 and IPv6.

### Subscription formats

Use the same subscription ID on the AmneziaWG and Xray accounts to form one set. Select the format
in the Xray account or replace the value of `format` in the URL. The examples use the default path.
Each Xray account can have several [local inbounds](xray-migration.md). Each binding contributes
the addresses available to that account, in publication order.

| Request | Response |
|---|---|
| `GET /sub/<id>` | Existing AmneziaWG feed or browser page |
| `GET /sub/<id>?format=xray` | Base64 of the UTF-8 list of Xray links |
| `GET /sub/<id>?format=xray-plain` | One `vless://`, `trojan://` or VMess v2 `vmess://` link per line |
| `GET /sub/<id>?format=xray-json` | JSON array of Xray profiles. Each has `remarks` and an `outbounds` array with one outbound tagged `proxy` |
| `GET /sub/<id>?format=mihomo` | YAML with `proxies`, an `AmneziaGeo` selection group and a `MATCH` rule for that group |
| `GET /sub/<id>?format=clash` | The same YAML for Clash Meta / Mihomo |
| `GET /sub/<id>?format=mixed` | Versioned JSON index with ordered `awg` and `xray` items |
| `GET /sub/<id>?format=mixed&routing=v1` | HTTPS index with eligible route references and shared presets |
| `GET /sub/<id>?format=happ` | HTTPS Xray links with compatible Happ routing profiles |
| `GET /sub/<id>?format=happ-json` | HTTPS Xray JSON with at most one routing profile |
| `HEAD /sub/<id>?format=mixed` with `If-None-Match` | Waits for an authenticated index revision to change |

Mixed index entries have `id`, `name`, `protocol`, `revision` and a same-origin download `url`.
Resolve each URL against the subscription origin. AWG keeps its numeric member ID. Xray has one
`xray-<UUID>` per inbound binding. Rename and reorder operations preserve member IDs. A request to
`/sub/<id>/xray-<UUID>` returns that binding's links in plain text. Append `?format=xray`,
`?format=xray-json`, `?format=mihomo` or `?format=clash` to select a different representation.
An expired or revoked file is unavailable even if an app retained its URL.

The Xray views use the same credentials and [published settings](xray-migration.md#check-the-settings-after-an-edit).
The REALITY private key, listener settings, sniffing and server socket options stay on the server.
The JSON and YAML exports convert each distinct link once. Choose a format the receiving application
can read and check the protocol and transport it implements.

#### Mixed routing index

The ordinary index keeps format 1. Adding `routing=v1` over HTTPS negotiates separate
[profile routes](profile-routes.md#subscription-aware-hello) and a shared `routingCatalog`.
Use the URLs returned by the index and the same access headers. The catalog URL has
`part=catalog` and a revision. It returns `presets` and `sources.items` once for all
eligible members. The member's `presets.ids` select its lists and `presets.only`
limits selection to those lists. Empty IDs withdraw the assignment.

Each member can carry `routes.state` set to `ready` or `removed`. For `ready`,
`source: "inline"` includes `data`. With `source: "subscription"`, request
the advertised member URL with `part=routes` and the advertised revision. The
body contains addresses, DNS, a FakeDNS flag and pools. Verify each part against
its SHA-256 digest. The file, routes and catalog have independent revisions.
A changed index does not require the unchanged tunnel file to be downloaded again.
The original mixed and native feeds remain available without this negotiation.

#### Happ export

Choose Xray and **Happ** or **Happ JSON** for ordinary or
[personal device links](personal-subscriptions.md#shared-routing-catalog).
Use the generated HTTPS URL. The panel projects eligible Xray nodes and prioritizes
the default preset. In text mode, each projected preset has a `happ://routing/add/`
entry. **Activate preset on import** uses `onadd` for the first entry. JSON carries
one profile in the `Routing` header and includes Xray `routing.rules` in the body.

The projection supports Proxy, Direct and Block for domain and network rules.
It supplies merged GeoIP and GeoSite URLs when available. `LastUpdated` changes
with the projected profile. A common first DNS IP can be exported. Server FakeDNS,
application matching, all-UDP policy and read-only enforcement are outside this
projection. The panel does not assign a Provider ID. Inspect
`X-AmneziaGeo-Happ-Warnings` for projection limits. Mandatory server lists can
prevent export. Keep the native format for AmneziaGeo-only access. Requests
without the required HWID cannot obtain a bound profile. Import success alone
does not confirm which rules or DNS the receiving application used.

#### Conversion limits

The JSON and YAML exporters accept REALITY over TCP or XHTTP. Vision requires VLESS over TCP.
The [link requirements](outbounds.md#xray-directions) also apply to these conversions.
Both exporters reject unknown or repeated link parameters.
The JSON array supplies outbound profiles. The receiving application supplies its own local listeners.

The YAML exporter has additional limits.

- TCP is available for VLESS, VMess and Trojan. Leave the XHTTP path, mode and host empty on TCP.
  XHTTP is available for VLESS only.
- An explicit XHTTP ALPN list must include `h2` and may also contain `http/1.1`. The REALITY
  spider path must be empty or `/`.
- For XHTTP, a session ID in the path requires the sequence number in the path. The exporter
  accepts headers, selected padding and upload settings, and XMUX. It rejects `noSSEHeader`,
  `scStreamUpServerSecs`, reversed ranges and simultaneous nonzero XMUX limits for
  `maxConnections` and `maxConcurrency`.
- A separate download channel can use its own address, port and security. Its XHTTP settings
  can override the host, path, headers and XMUX. Use the same mode as the upload, `auto` or
  an empty mode. The `stream-one` mode uses one channel.

If any selected variant cannot be converted, the server returns **HTTP 406** for the whole request.
Request the affected binding separately to check its settings, or use `?format=xray-plain` to read
the original links. An Xray view with no eligible members returns HTTP 404. If its source is
temporarily unavailable, the server returns HTTP 503.

### Device and address limits

The client policy can restrict the subscription to selected published variants. If all allowed variants
are hidden, disabled or detached, the server omits that profile. To remove the filter, explicitly save
an empty list. A client with a positive device limit needs one nonempty `X-Hwid` request header.
Use one stable installation ID of 1 to 128 characters without commas or control characters.
Send it on [hello](xray-hello.md#shared-endpoint-and-installation-identity), feed, file and watch requests.
The server remembers a device digest on first use and refuses new devices after the limit is reached.
Reset the limit to zero to clear the device list. The header identifies a requesting installation.
Treat the URL as a secret even when this option is enabled.

A request without a device cannot obtain a restricted profile. This includes new static publications,
replicas and hello requests without device information. Refresh or revoke older publications separately.
To invalidate a previously copied link, remove the binding or disable the account.

When updating a client policy, read `policyRevision` from the client and send its quoted value
in `If-Match`. HTTP 412 means the policy changed. Reload the policy before resubmitting edits.
A legacy request that omits `limitHwid` or `hostIds` preserves their current values.

### Publish a version locally

Use the same account and `Subscriptions__Directory` for the server and the local publish command. Give the
account sole write access to the store directory and keep publication files private. The database and its
backups contain the subscription secrets and exported configurations.

```bash
./AmneziaGeo.Server.Subscriptions.Host publish /path/to/private/publication.json
```

An operator with `access:write` and `clients:write` can export the current set with
`POST /api/subscription/publication`. Pass `id`, a positive `version` and an optional UTC `expiresAt`
as JSON. Save the response in a private file and publish it on the subscription host. Publish the
next snapshot through the same command after source changes. The host can serve the current
snapshot when the panel is unavailable. The expiry bounds how long an offline host can continue to
serve that snapshot. To revoke before expiry, publish a higher version with `isEnabled: false`.

A publication contains one complete subscription. The following example uses placeholders for profile material.
Replace them with a matching `.conf` export, `vpn://` link and client public key before publishing.

```json
{
  "format": 1,
  "id": "replace-with-a-private-subscription-id",
  "version": 1,
  "isEnabled": true,
  "configs": [
    {
      "memberId": 1,
      "endpointId": 1,
      "name": "Office",
      "interface": "awg0",
      "endpoint": "vpn.example.net:443",
      "fileName": "Office.conf",
      "text": "REPLACE_WITH_EXPORTED_CONFIG_TEXT",
      "link": "vpn://REPLACE_WITH_EXPORTED_LINK_PAYLOAD",
      "updated": "2026-12-04T10:00:00Z",
      "default": false,
      "required": false
    }
  ],
  "publicKeys": ["REPLACE_WITH_BASE64_CLIENT_PUBLIC_KEY"],
  "upload": 0,
  "download": 0,
  "total": 0
}
```

- `id` is the case-sensitive URL secret. Use up to 64 Latin letters, digits, hyphens or underscores.
- `version` is a positive integer scoped to that ID. Publish a higher version for every change. Repeating the
  current version with identical content succeeds without updating it. The store rejects older versions and
  different content for the current number.
- `configs` contains the ordered profiles exposed to clients. Use distinct positive `memberId` values and keep
  them stable between versions. Put the client-facing VPN endpoint in the export and use the exact `.conf` and
  `vpn://` pair for each profile. `endpointId`, `updated`, `default` and `required` carry the source metadata.
- `publicKeys` lists the WireGuard client public keys permitted to take a device hold, as base64 of 32 bytes each.
  List a key here if it should retain that permission even while its profile is absent from `configs`.
- `upload`, `download` and `total` are the published usage snapshot. Supply byte counts, with `total` set to zero
  for unlimited usage. The host serves these values until another version is published.
- Format 2 adds an optional `xray` array with a stable binding UUID `id`, `name`, ordered Xray
  `links` and optional UTC `expiresAt` per binding. The optional top-level `expiresAt` applies to the
  whole publication, including device holds. The optional `order` array lists each member ID once
  across both protocols. Linked servers exchange format 2 profiles when both support Xray replicas.

Publication replaces the served version in one transaction. An enabled subscription with no profiles has an
empty feed. To revoke access, publish a higher version with `"isEnabled": false` and empty `configs` and
`publicKeys`. The URL then returns 404. Publishing a higher enabled version restores the subscription at the
same URL. Previous versions remain private in the local database.

### Read a publication

Use `https://subscriptions.example.net:2096/sub/<id>` with the configured host, port and path. The usual feed
format, browser page and response headers are shared with the panel. `GET /sub/<id>/<number>` returns
the AmneziaWG profile's plain-text `vpn://` link. Xray members use the
[binding URLs](#subscription-formats). The feed's `ETag` changes when the feed body changes. A device takes or
releases a hold with `POST` or `DELETE /sub/<id>/hold`, an `X-Hwid` header and the member public key in
`{"key":"<publicKey>"}`.

### Watch a subscription

The panel, standalone service and authorized full replicas support conditional `HEAD` requests
at the HTTPS subscription URL. Send the previous strong `ETag` in `If-None-Match`. The server
checks access and waits up to 25 seconds. A change returns HTTP 200 with the new `ETag` and
`X-AmneziaGeo-Subscription: 1`. An unchanged subscription returns HTTP 304. Neither response
contains configuration data. A client can then use `GET` and verify the downloaded content
against the announced revision.

After a disconnect, repeat the request with the last applied revision. A different revision
is reported immediately. Clients with public access to individual profiles use the signed
[linked server requests](outbounds.md) instead. A public copy cannot restore a lost private key.

### Replicate a publication

Link this service under the **Subscriptions** role using the [federation CLI](configurations.md#replicate-with-linked-servers).
Use `grant-public` to share public details for every profile in a publication. In **Partial** trust mode,
the server can only receive these details. Full copies require **Full** on both ends and a separate
`grant` for the publication. The recipient tracks updates and can serve the last accepted snapshot
for up to 24 hours during an outage. The original URL and device hold access remain with the issuer.

The public URL returns a JSON object with `view`, `role` and an ordered `profiles` array. Append
`/{memberId}` to a public subscription URL to read a single entry by its stable ID. A client needs
a matching local profile and keys to apply public updates. Initial setup requires a full profile
from an authorized owner.

In the panel, open the recipient under **Subscriptions** and enable **From us**. Use **Subscriptions
to share** to select AmneziaWG profiles, or **Xray and mixed subscriptions** to select an Xray
account's complete subscription. A complete subscription includes future members sharing that
subscription ID. Select individual Xray bindings in **Xray profiles** under the **Amnezia** role.
A full grant requires **Full** trust on both sides. See
[the two views and their permissions](outbounds.md#replicate-subscriptions-and-configurations).

A full subscription replica serves AmneziaWG at its unqualified URL. Use the
[subscription formats](#subscription-formats) to request Xray links, JSON, YAML or the mixed
index with member download URLs. The grant's URLs use a separate token. Keep them private.

Individual Xray links exported from the HTTPS panel can advertise a subscription
and its permitted mirrors through [Xray hello](xray-hello.md).

The public JSON includes an optional `xray` array with stable binding IDs, address variants and
expiry. If present, `order` lists the available entries across both protocols. Each Xray variant
contains the host, port, transport and security type. A client applies these
values to the matching local profile using its existing credential and private settings. Append
`/xray-<binding-id>` to a public subscription URL to read one Xray projection. Mirrors serve
received copies under the original grant. Grants created at the mirror select local profiles.

The peers negotiate Xray snapshot support during the existing HTTPS exchange. Older peers continue
to receive eligible AmneziaWG copies. The last accepted snapshot can be served during an outage up
to the exchange cache lifetime or its published expiry, whichever comes first. The next accepted
snapshot applies changes and revocations. Regular VPN destination selection follows the VPN catalog.
