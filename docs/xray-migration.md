# Managing and recovering Xray

AmneziaGeo runs the bundled Xray-core process for the VPN role. The panel manages inbounds, accounts,
publication settings and routing locally. The existing routing rules and balancers can select a
[linked server](outbounds.md#xray-directions) as the next hop.

An Xray account can use several inbounds at once. All of its bindings share one credential UUID,
subscription ID, access policy and traffic counters. Each binding has its own stable profile ID.
Give a separate account to each user who needs independent limits or revocation.

| Protocol | REALITY transport | Credential in the connection profile |
|---|---|---|
| VLESS | XHTTP or TCP, with optional Vision on TCP | Account UUID in `id` |
| VMess | XHTTP or TCP | Account UUID in the VMess v2 profile, `aid` set to `0` |
| Trojan | XHTTP or TCP | Account UUID as the password, in hyphenated `Guid-D` form |

Use the individual connection link to configure the next hop on another server. To use a remote
server as the next hop here, import the link it issues under **Routing → Linked servers**.
Each side manages its own accounts and listeners.

## Set up the first inbound

1. In **Overview**, check the installed Xray-core version. The Linux packages include Xray-core 26.12.22.
   For a custom installation, set `Xray__Executable` to an executable accessible by the server account.
2. In **Interfaces**, create an Xray inbound. Choose the protocol and transport. The defaults are
   VLESS, XHTTP and REALITY. Set the listen address and port, the published address and port,
   REALITY target, server names and short IDs. For XHTTP, set the path and mode. For VLESS over
   TCP, choose an empty flow or `xtls-rprx-vision`. Leave the private key field empty to generate a
   key. On an existing inbound an empty field preserves the current key.
3. Review the changes, save and enable the inbound. Confirm the running inbound count. Check that the
   external address reaches this port through the host firewall and any upstream port forwarding.
4. Select or create a client and attach the inbound. Use its individual link for a single configuration
   or its [subscription URL](subscriptions.md#subscription-formats) for updates.
5. Preview routing in the panel. Check the rules, DNS, outbound and balancer references, resolve
   any blocking issues, then test the selected inbound and destination. Confirm real traffic separately.

## Check the settings after an edit

| Setting | Where to verify it |
|---|---|
| Listen address, port and enabled state | Inbound, running count and a connection to the published endpoint |
| Protocol, transport and flow | Inbound summary and a freshly exported profile. Xray-core calls TCP `raw` |
| XHTTP path, mode, headers, padding, XMUX and download channel | Reopened inbound and the XHTTP options in the connection profile |
| XHTTP server limits, REALITY target and fallback limits, socket options and sniffing | Reopened inbound and local core validation |
| REALITY key, short IDs and server names | An unchanged key produces the same public key. The private key stays on the server |
| Published host, port, variants, visibility and order | Individual link list and refreshed subscription |
| Account, access period, quota, address limit and group | The client record across all attached inbounds |
| Routing and balancers | Routing preview, route test and a live request through the selected outbound |

Switching to TCP keeps the saved XHTTP options for a later switch back. Only the selected transport
appears in the running listener. A protocol change preserves the account UUID and binding ID.
Refresh the subscription or replace a copied link after changing the protocol or transport.

The panel validates changes with the installed core, including disabled inbounds. Changing the running
configuration restarts the local core and can interrupt active connections. If a listener fails to
start or the database refuses the write, the panel tries to restore the previous running configuration.
Check the running count and refresh the preview before retrying. A concurrent change makes the panel
reload the committed revision.

The Mihomo export sets [`support-x25519mlkem768`](https://wiki.metacubex.one/en/config/proxies/tls/)
in `reality-opts` for the bundled Xray-core. If a REALITY handshake fails, compare the inbound's
`minClientVer` and `maxClientVer` with the
version sent by the client. For example, [Mihomo v1.19.36](https://github.com/MetaCubeX/mihomo/blob/v1.19.36/component/tls/reality.go#L66-L71)
sends `1.8.2` in the REALITY handshake. A higher minimum excludes that client. Check the handshake
and traffic separately from downloading and parsing the subscription.

## What the panel saves

The panel stores its Xray data in the same `server.db` as its other VPN settings.

| Tables | Contents |
|---|---|
| `XrayCore` | Panel ID, next inbound number, revision, routing switch and protected routing template |
| `XrayInterfaces`, `XrayInboundSettings`, `XrayVariants` | Interface identity, listener and protocol settings, protected options and ordered publication variants |
| `XrayClients`, `XrayConfigurations` | Accounts, protected credentials, subscription IDs and the bindings between accounts and interfaces |
| `XrayClientPolicies`, `XrayDevices`, `XrayHostGrants` | Limits, usage, device digests and access to selected publication variants |

The panel commits a local binding change and the corresponding Xray settings in one transaction.
Removing one binding preserves the account and its other bindings. The panel saves traffic samples
separately, including a sample before a change and a final attempt on an orderly shutdown.

On the first load after an upgrade, the built-in migration reads the previous protected AmneziaGeo
snapshot from `XrayCore.Configuration`, writes the related rows and clears the old snapshot in the
same transaction. This migration covers only snapshots created by AmneziaGeo. Keep the matching
protection keys available during the upgrade. Check the profile IDs and settings after restart.

## Back up and restore

1. Record the server and core versions, enabled roles, public addresses, routes, peers and volume paths.
   Keep the installed version available for rollback.
2. Save the [database backup](install.md#moving-to-another-server). It includes the local Xray
   tables and their relationships. Save the matching `federation-keys/`
   directory from the server state volume as well. A database download alone cannot decrypt the keys.
   Preserve server configuration, certificates and any standalone publication store. Restrict access to
   the complete backup. Stop writers before making a filesystem copy of the state.
3. Restore all of these files and their permissions together while the destination is stopped. Start
   the same server version in isolation. If protection keys are unavailable, recover the original key
   ring before changing the configuration.
4. Check the inbound and client IDs, enabled state, settings, REALITY public key, subscription URL,
   account limits and route decisions. Refresh a subscription and send traffic before cutover.
5. Stop the old listener before switching the public address. To roll back, stop the new instance,
   restore the previous application, state and keys together and repeat the same checks.
