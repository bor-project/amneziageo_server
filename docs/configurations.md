# Standalone configuration server

The configuration server serves published VPN profiles over HTTPS from its own SQLite database. The operator
creates or exports profiles in the panel, prepares a publication, and imports it with the local command. The
server stores each accepted version and reads the latest one on each request. It can run independently of the
VPN, panel, subscriptions server, and updates server.

Use the [component installer](install.md#install-standalone-components) to install the role as a
native package or Docker service.

## Build and run

Build the package from a source checkout with .NET 10.

```bash
staging=$(mktemp -d)
bash deploy/publish.sh --configs "$staging/amneziageo-configs"
```

Extract the resulting tarball into the deployment directory. Run the self-contained executable as the account
that owns the configuration data. Set absolute PEM paths for a certificate chain and its private key. The
certificate must cover the hostname clients use.

```bash
export Configs__Directory=/srv/amneziageo-configs
export Configs__Certificate=/etc/ssl/configs/fullchain.pem
export Configs__CertificateKey=/etc/ssl/configs/privkey.pem
./AmneziaGeo.Server.Configs.Host
```

| Environment setting | Default and purpose |
|---|---|
| `Configs__Directory` | `/var/lib/amneziageo-configs`, the directory holding `configs.db` |
| `Configs__Listen__0` | `127.0.0.1`, the first IP address to bind. Set `Configs__Listen__1` and subsequent entries for more addresses |
| `Configs__Port` | `2097`, the HTTPS port |
| `Configs__Path` | `sub`, the path prefix |
| `Configs__Domains__0` | Optional first accepted HTTP host. An empty list accepts any host. Local loopback checks also work with other hostnames |
| `Configs__Certificate` | Absolute PEM path to the TLS certificate chain |
| `Configs__CertificateKey` | Absolute PEM path to the TLS private key |
| `Configs__IsEnabled` | Set to `false` to suspend profile delivery |

`GET /health` returns HTTP 204 over TLS. For remote clients, bind a reachable IP address.

## Publish and read profiles

Run the executable and its local commands with the same account and `Configs__Directory`. Restrict access to
the directory, database, backups, and import and export files. Publication files contain access secrets and
VPN profile private keys.

```bash
./AmneziaGeo.Server.Configs.Host publish /path/to/private/publication.json
```

Use format-1 JSON with one complete snapshot per access group. Keep each profile's positive `memberId` stable
and use the corresponding exported `.conf` text and `vpn://` link. Use a generated secret for the case-sensitive group URL `id`.
Include the public keys and usage snapshot when preparing the same publication for a subscription. The JSON
fields and an example are in [Publish a version locally](subscriptions.md#publish-a-version-locally).

A higher `version` replaces the group's current snapshot in one transaction. Repeating the current version
with identical content succeeds. The store rejects older versions and different content for a version already
served. To revoke access, publish a higher version with `"isEnabled": false` and empty `configs` and
`publicKeys`. A higher enabled version restores the profiles at their existing URLs. Revocation takes effect
on subsequent HTTP requests.

Read a profile with `GET /<prefix>/<id>/<memberId>`. The public URL has the same structure as an individual
configuration URL in the panel's `hello` response. Only the matching member of an enabled group is served.
Unknown secrets, missing members, and revoked groups return HTTP 404. Treat the full URL as a credential.

A successful response contains the original `vpn://` link as plain text with `Cache-Control: no-store` and
`X-AmneziaGeo-Subscription: 1`. Its quoted `ETag` is the lowercase SHA-256 digest of the response body and uses
the same calculation as the item revision in [the panel's service response](services.md).

## Pass a version to the subscription server

Put the group's ID on a single line in a private file. The export command writes the latest snapshot, including
a revocation, to a new private JSON file. Use a fresh output path for each export.

```bash
./AmneziaGeo.Server.Configs.Host export /path/to/private/group-id.txt /path/to/private/export.json
```

Transfer the file privately to the subscriptions server and publish it there with the same account and
`Subscriptions__Directory` as its HTTPS process.

```bash
./AmneziaGeo.Server.Subscriptions.Host publish /path/to/private/export.json
```

Each server uses its own stored copy. Repeat the export and local publish after an update or revocation you want
to deliver through the subscription. Give users the individual HTTPS URL for a direct download. Publish the
snapshot to the [subscription server](subscriptions.md#standalone-subscription-server) for configuration
discovery, automatic refresh, and device holds. The VPN endpoint answers hello and advertises its features.

## Replicate with linked servers

Run the federation commands as the same account and with the same environment as the HTTPS process. On the
standalone subscriptions server, use the same commands with the subscriptions executable. A configuration
server pairs for the `configs` role. A subscription server pairs for the `subscriptions` role. The direction
is relative to the server on which you run the command. Use the opposite direction on its partner, or use
`both` on both servers.

1. On the recipient, create an invitation with its public HTTPS address. Save the invitation to a private
   file and transfer it to the publisher. It expires after 15 minutes. A linked panel can issue this
   invitation in **Linked servers**. Select **Configurations** for a configuration server or **Subscriptions**
   for a subscription server.
2. On the publisher, apply the invitation with the publisher's own HTTPS address. The command returns the
   linked server ID. Use `federation list` to see the addresses, roles, directions, and last exchange.
3. Put the ID of the local publication in a private one-line file. Grant this linked server access only if
   it may hold the private keys in the publication. Capture the new URLs from the command output. The grant
   keeps the same URLs as the publication is updated.
4. Trigger an exchange with `federation refresh` or wait for the periodic check. For a linked panel, use
   **Check** in the linked server card.

Example for two configuration servers. Run the first command on the recipient:

~~~bash
umask 077
./AmneziaGeo.Server.Configs.Host federation invite https://mirror.example.net:2097/ receive > invitation.txt
~~~

On the publisher, apply the transferred invitation. This example uses `jq` to read the peer ID:

~~~bash
peer_id=$(./AmneziaGeo.Server.Configs.Host federation pair https://publisher.example.net:2097/ send /path/to/private/invitation.txt | jq -er .serverId)
./AmneziaGeo.Server.Configs.Host federation grant "$peer_id" /path/to/private/group-id.txt
./AmneziaGeo.Server.Configs.Host federation refresh "$peer_id"
~~~

The recipient subscription URL serves the complete set of links. Its member URLs serve the matching
`memberId`. A configuration server issues member URLs for a grant. For example, use the following paths
under the recipient's HTTPS address:

- `/api/federation/subscriptions/<mirror-token>` serves a replicated subscription on a subscription server.
- `/api/federation/configs/<mirror-token>/<memberId>` serves one member. Use the same member ID across versions.
- `/api/federation/configs/<mirror-token>` also works when the publication has exactly one member.

Use `federation revoke <peer-id> <group-id-file>` to remove a grant and `federation remove <peer-id>` to
remove a link. A published revocation or a removed grant takes effect on the recipient after its next
successful exchange. Removing the receiver's link stops mirror delivery immediately. A receiver can use
its last accepted snapshot for 24 hours if a peer is unavailable. Copies remain available across restarts
when the receiver retains its data directory.

Keep the `federation` subdirectory of the component's data directory private and include it in any backup
that should preserve the server's identity and accepted copies. Configure `Federation__AllowedPrivateAddresses__0`
and subsequent entries if a linked hostname resolves to a private address you explicitly trust. The two
servers verify HTTPS certificates, including when private addresses are allowed. Keep invitations and
mirror URLs out of shared logs and shell arguments.
