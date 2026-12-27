# Managing and recovering Xray

AmneziaGeo runs the bundled Xray-core process for the VPN role. The panel owns the inbounds, accounts,
routing and publication settings. The current inbound profile is VLESS over XHTTP with REALITY.
A remote server, including one managed by 3X-UI, can supply a VLESS endpoint for an outbound chain.
The local server needs neither the remote panel's management URL nor its API credentials.

## Set up the first inbound

1. In **Overview**, check the installed Xray-core version. The Linux packages include Xray-core 26.12.22.
   For a custom installation, set `Xray__Executable` to an executable accessible by the server account.
2. In **Interfaces**, create an Xray inbound. Set the local listen address and TCP port, the external
   address and port, XHTTP path and mode, REALITY target, server names and short IDs. Leave the key
   field empty to generate a key. On an existing inbound an empty key field preserves its key.
3. Review the changes, save and enable the inbound. Confirm the running inbound count. Check that the
   external address reaches this port through the host firewall and any upstream port forwarding.
4. Select or create a client and attach the inbound. Use its VLESS URL for a single configuration
   or its [subscription URL](subscriptions.md#subscription-formats) for updates.
5. Preview routing in the panel. Check the rules, DNS, outbound and balancer references, resolve
   any blocking issues, then test the selected inbound and destination. Confirm real traffic separately.

## Check the settings after an edit

| Setting | Where to verify it |
|---|---|
| Listen address, port and enabled state | Inbound, running count and a connection to the published endpoint |
| XHTTP path, mode, headers, padding, XMUX and download channel | Reopened inbound and the transport options in the VLESS link |
| XHTTP server limits, REALITY target and fallback limits, socket options and sniffing | Reopened inbound and local core validation |
| REALITY key, short IDs and server names | An unchanged key produces the same public key. The private key stays on the server |
| Published host, port, variants, visibility and order | Individual link list and refreshed subscription |
| Account, access period, quota, address limit and group | The client record across all attached inbounds |
| Routing and balancers | Routing preview, route test and a live request through the selected outbound |

The panel validates changes with the installed core, including disabled inbounds. A stale preview must
be refreshed. If the new listener fails to start, check the conflict, confirm the previous revision is
running and retry from a fresh preview. A change to the running configuration restarts the local core
and can interrupt active connections. Account traffic is sampled periodically.

## Back up and restore

1. Record the server and core versions, enabled roles, public addresses, routes, peers and volume paths.
   Keep the installed version available for rollback.
2. Save the [database backup](install.md#moving-to-another-server). It includes the protected local
   Xray configuration and the interface and client mappings. Save the matching `federation-keys/`
   directory from the server state volume as well. A database download alone cannot decrypt the keys.
   Preserve server configuration, certificates and any standalone publication store. Restrict access to
   the complete backup. Stop writers before making a filesystem copy of the state.
3. Restore all of these files and their permissions together while the destination is stopped. Start
   the same server version in isolation. If protection keys are unavailable, recover the original key
   ring before changing the configuration.
4. Check the inbound and client IDs, enabled state, settings, VLESS public key, subscription URL,
   account limits and route decisions. Refresh a subscription and send traffic before cutover.
5. Stop the old listener before switching the public address. To roll back, stop the new instance,
   restore the previous application, state and keys together and repeat the same checks.

## Existing external bindings

Existing references from an earlier external-panel installation remain associated with their original
instance. They cannot provide the remote private keys. Recreate a local inbound from the settings
controlled by its owner, reissue client profiles as needed and verify the replacement before removing
old bindings. There is no automatic conversion of an external panel database. Leave independently
managed servers and their backups under their own administration.
