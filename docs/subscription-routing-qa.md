# Subscription routing acceptance matrix

Use one server build and one client build per supported platform for the entire run. Record their versions and commit IDs, the Xray core version and each Happ version before starting. Keep the same server data between steps. After a fix, start a new run for the changed build and link the original failure.

## Automated checks

Use the already built test projects with the configuration used to build them. In the server development container, set `XRAY_TEST_EXECUTABLE` to the installed Xray executable. The live geo test reports a skip when that file is absent.

```sh
dotnet test amneziageo-tests/AmneziaGeo.Server.Tests/AmneziaGeo.Server.Tests.csproj \
  --no-build -c "$CONFIGURATION" \
  --filter 'FullyQualifiedName~MixedRoutingTests|FullyQualifiedName~PersonalAccessTests|FullyQualifiedName~SubscriptionGeoTests|FullyQualifiedName~ServiceTests|FullyQualifiedName~XrayHelloApiTests|FullyQualifiedName~Happ' \
  --logger 'trx;LogFileName=subscription-server.trx'
```

From the client repository in the Windows x64 test environment, run the matching client checks.

```powershell
dotnet test amneziageo-tests/AmneziaGeo.Tests/AmneziaGeo.Tests.csproj `
  --no-build -c $env:CONFIGURATION -p:Platform=x64 `
  --filter 'FullyQualifiedName~SubscriptionRefreshTests|FullyQualifiedName~SubscriptionHelloSyncTests|FullyQualifiedName~Happ' `
  --logger 'trx;LogFileName=subscription-client.trx'
```

Record passed, failed and skipped counts separately. Check that `XrayReadsThePublishedDatabasesAndDomainAttributes` ran. It tests the two downloaded databases with Xray. Confirm actual application behavior in the remaining steps.

## Shared fixture

1. Use isolated test devices A and B, a primary server, a permitted mirror and a delegated node with a different resolver. Prepare ordinary mixed v1 and personal v2 subscriptions. Each has an AWG profile, an Xray profile and a fallback. Give A and B access to one shared ordinary configuration. Keep a second independent VPN connected where supported.
2. Assign two presets with distinct rules. Start with one editable default and one protected preset. Include a shared category in two enabled sources with different answers. Add project categories `geoip:ag-net` and `geosite:ag-media` with test destinations and an attributed domain. Record the expected winner from the panel's configured order.
3. Use controlled targets for Proxy, Direct and Block. Verify that all three respond outside the test VPN. Record the direct and VPN egress aliases. Use a unique name per probe in a controlled DNS zone. Log requests at the intended resolver and the control resolver. Use distinct targets for the second VPN.
4. Record UTC times, per-resource HTTP method, status, body bytes and opaque revision aliases. Count the hello, index, configuration, routes, catalog, geo files and confirmations separately. Mark conditional GET and HEAD explicitly. Omit URLs, query strings, credentials, QR images, keys, device identifiers, real addresses and response bodies from shared evidence.
5. On each supported platform run the native cases for AWG and Xray with both subscription versions. Use inline delivery and on-demand delivery wherever selectable. On Windows and Linux test concurrent VPNs. On Android and TV record the supported VPN mode and use an unaffected control profile when simultaneous VPNs are unavailable.

## AmneziaGeo

Start each change from a fully applied snapshot. Change one input at a time. Compare request counts, resource revisions, local selection, active route and actual resolver before and after each change.

| ID | Action | Evidence required |
| --- | --- | --- |
| N01 | Import both delivery modes. Refresh and reconnect twice. | Negotiated hello keeps access, defaults, restrictions and linked nodes. The managed sections come from the subscription. Inline data needs no separate routes request. One catalog serves the authorized profiles. The second complete refresh transfers no unchanged configuration, routes or catalog body. |
| N02 | Refresh A while B still reports its earlier version. Compare a legacy client and standalone profiles. | A reports current and B still sees the change. The legacy client retains its previous contract. A standalone AWG file with `ag-routes: hello` and a standalone Xray profile still receive their own routes through authenticated hello. An exported compatible AWG file retains AllowedIPs. |
| N03 | Change a CIDR, then one delegated resolver, then FakeDNS pools. Test both address families. | Only affected route data changes. Detached delivery reuses unchanged configuration files. Inline AWG may change with its embedded addresses. A fresh DNS probe reaches the correct node. For FakeDNS, check the returned address against its pool and verify that connecting to it reaches the intended target. |
| N04 | Change only a preset, its name, order, default, read-only flag, required policy and rules in separate passes. | Catalog or assignment changes reach both bindings without downloading unchanged VPN files. A default applies only when no choice exists. Editable changes are offered, protected changes apply, and a short hello preserves restrictions. The original manual choice survives an unrelated update. |
| N05 | Rename a shared preset, create a same-name preset from another issuer, restart, remove one assignment and finally withdraw the last. | Identity follows issuer and preset ID. Shared entries survive the first removal. An absent field leaves prior data intact. Explicit removal clears only the withdrawn assignment and its unused dependencies. |
| N06 | Change one geo source, reorder two conflicting sources, disable one, then remove it. Try a malformed download and recover. | The last enabled source with a nonempty answer wins. Check actual packets against that answer. Retain the previous verified data on failed replacement. Repeated reads reuse unchanged files. Local sources retain their order. |
| N07 | Switch to local routing, change a server CIDR and switch back. | The local VPN stays up and its effective routes remain stable during the cache update. Mandatory restrictions remain active. Returning to server routing uses the fresh verified addresses. |
| N08 | Interrupt the first required download, then interrupt an update to a working set. Retry with a 304 index response. Race two imports and deliver an older reply last. | A missing part is retried after 304. A working snapshot survives an incomplete update. No application confirmation precedes verification of all required parts. The delayed reply cannot replace newer data or duplicate profiles. An obsolete part returning 412 triggers a fresh index. |
| N09 | Change only priorities, stop the primary, switch the preferred fallback and restore the primary. Repeat while the second VPN is active. | Observe the chosen exit, destination routes and resolver on every switch. Verify expected return behavior under the configured priorities. The independent VPN keeps its routes, DNS and live stream. |
| N10 | Switch to a permitted mirror. Try another device's file and withdraw A while its data is cached. Restore A and recheck B. | The mirror respects the authorized composition and stable catalog. Per-node DNS stays scoped. Foreign or revoked requests for protected parts fail. Cached credentials cannot restore access. B is unaffected. Reapproval uses the current generation. |
| N11 | Adopt an existing AWG configuration with a different address list into a personal subscription. Compare first issuance with reapproval and template change. | The subscription policy applies on first issuance and after reapproval. Check addresses, resolver, FakeDNS, usage and an unrelated standalone profile. Record the comparison for AG-1349. |
| N12 | Generate personal invitations for AWG, Xray and both. Compare QR, copied link and downloaded image locally. Refresh after changing exclusions. | All three representations within a selection agree. The selected protocols persist through refresh and mirror changes. Access stays scoped to one device and subscription. No extra device or duplicate configuration appears. |

## First connection under delay

Repeat for Linux (AG-1327), Windows (AG-1328), Android and TV (AG-1329). Use a new authorized test profile with no verified routes. Verify the control receiver before and after the test to distinguish a broken probe from blocked traffic.

1. Delay the required subscription routes response at the test server. For inline delivery delay the index that carries them. In the separate standalone compatibility case delay hello.
2. Start counting test UDP packets and fresh DNS names before connection. Keep sending them throughout authorization, wait, download and application. Record first and last probe IDs, direct and tunneled receiver counts, DNS resolver counts and the policy application time.
3. Confirm **zero protected packets and DNS queries on the direct path** during the wait. Required service requests and the independent VPN must still succeed. Release the response and verify the chosen route and resolver. Repeat with cancellation and timeout. Confirm temporary restrictions are removed after the attempt ends.

## Happ and external subscriptions

Record the result separately for each available Happ build. Reset only the test subscription between first-import cases. Keep the existing selection during update cases. Record import, profile activation, connection, enforcement, DNS, refresh and reconnect as separate observations.

| ID | Action | Evidence required |
| --- | --- | --- |
| H01 | Issue both an ordinary and a personal Happ invitation. Test the Xray-only selection, missing or different hardware ID, an AmneziaGeo-only profile and withdrawal. | Only authorized Xray links appear. Restricted profiles are excluded or refused. A link for a revoked device cannot refresh. No secondary subscription or device is created. |
| H02 | Import the text format with two compatible presets. Run `add` and `onadd` separately. Choose the second preset and another connection manually. | Record which profiles appeared and which became active. Repeat with no changes, change a single rule, update and reconnect. Record whether the manual choice survived. Compare profile names and `LastUpdated` across revisions. |
| H03 | Repeat in JSON format. Inspect the response locally, then repeat the same probes in the actual app. | Record the single routing profile, routing header, native Xray rules, selected DNS and any warnings. Compare the effective behavior of the header and embedded rules. Record any platform that ignores one of them. |
| H04 | Send fresh probes for Proxy, Direct, Block, project domains, IP categories and an attributed domain. Change only the geo source data and refresh. | Proxy exits at the VPN, Direct uses the control path and Block reaches neither receiver. Verify resolver logs and the successful control. Both geo URLs use one new content version. Unchanged profiles and files retain their version. Record the first moment when new rules actually affect traffic. |
| H05 | Exercise application rules with and without Provider ID, conflicting DNS, server FakeDNS, unsupported options and oversized profiles. | Record the response status, warning codes, app behavior and platform limits. A mandatory policy that cannot be represented must fail closed. An unsupported optional rule must be identifiable. Record any case where a valid connection imports but routing differs. |
| H06 | In AmneziaGeo import an external Xray subscription with Happ routing in headers and body. Repeat with Base64, duplicate, malformed and oversized entries, older versions, a newer version and source removal. | Supported rules remain recommendations scoped to their source. Manual choices and valid connections survive optional failures. Stale data cannot overwrite newer rules. Disabling or revoking the source leaves unrelated subscriptions intact. |

## Run record

Create one row per case, platform, protocol and delivery mode. Use `pass`, `fail`, `blocked`, `unsupported` or `skipped`. Give the reason and the last confirmed step for every result other than a pass. Link failures to the affected component and repeat each failed case after correcting it. Attach the same sanitized evidence to related issues.

```csv
run,case,utc,os,app,app_build,server_build,xray_build,feed,protocol,delivery,phase,result,expected_exit,actual_exit,expected_dns,actual_dns,protected_sent,direct_received,vpn_received,notes
```

Record HTTP observations in a second table. Use short local aliases such as `r1` and `r2` for repeated revisions. Record a zero-byte response separately from an absent request.

```csv
run,case,phase,device_alias,node_alias,resource,method,status,requests,total_body_bytes,before_revision,after_revision
```
