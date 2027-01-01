# Server routes for a profile

Choose a template on the personal subscription. Its **Fetch routes from the server**
switch applies to all current and future devices and profiles. The switch is off on
upgrade. The issuer calculates a separate result for each binding. A different endpoint
can provide a different DNS resolver or support different [server-side FakeDNS](dns.md#server-side-fakedns-for-xray)
features. A mirror or a display name change leaves the binding intact.

| Delivery | AWG | Xray |
| --- | --- | --- |
| Inline | Normal AllowedIPs, including any required panel DNS and synthetic routes | Standard link plus the route object in the signed personal index |
| On demand | A single `# ag-routes: hello` line in the peer section and no AllowedIPs entry | Standard link plus the route announcement in the signed personal index |

For an individual AWG profile use **Fetch routes from the server for standalone profiles**
on its template. That switch is independent of the subscription switch. A marked file
requires an agent that understands the marker and can reach the endpoint's services.
The marker contains no host or URL. Use inline delivery for older clients.

For an individual [Xray export](xray-hello.md), assign
`XrayHello:Profiles:<configuration-guid>:TemplateId` to an existing template, or to
`0` for the configured default. An authenticated hello can return routes independently
of subscription publication. Standard VLESS, Xray JSON and third-party feeds receive
no extra routing fields. A [Happ export](subscriptions.md#happ-export) is a separate
projection with its own format limits.

## Subscription-aware hello

An installed AmneziaGeo client can negotiate `subscriptionSync` using `mixed-v1`
with `routing: "v1"` or `personal-v2` with its approved installation. The offer
names the managed sections. `current` and `changed` carry the subscription revision.
`check` requests an index check without claiming a revision. The short reply still
provides service settings and restrictions. Omitting a managed section from hello
preserves the current assignment. Use the subscription state to withdraw it.

The [mixed routing index](subscriptions.md#mixed-routing-index) separates AWG network
settings from the downloadable tunnel file. Inline delivery includes route data in the
index. On-demand delivery supplies its revision and URL. Editing only an address or DNS
updates the network revision independently. The [personal signed index](personal-subscriptions.md#signed-index)
uses its own device-bound links and authorization. The standalone hello procedure below
continues to apply to individual files.

## Route object

The optional `routes` object belongs to a verified hello response or a specific
[personal index item](personal-subscriptions.md). Its fields use camel case.

| Field | Meaning |
| --- | --- |
| `state` | `ready` includes the explicit empty set. `removed` withdraws a previous policy. A missing feature makes no withdrawal claim. |
| `source` | `inline` or `hello` according to the delivery choice. |
| `updated` | UTC timestamp of the last observed change to the effective content for this binding. Persisted with millisecond precision and advanced monotonically. |
| `revision` | Lowercase SHA-256 of the UTF-8 content described below. Separate from the file digest and the signed index version. |
| `addresses` | IP addresses or prefixes, deduplicated and sorted in ordinal order. |
| `dns` | Resolver IP addresses in preference order, with duplicates removed. |
| `fakeDns` | True when a server resolver and a synthetic range are available to this profile. |
| `pools` | Synthetic prefixes in ordinal order. Route these with the resolver through this profile. |

Join these six lines with LF, without a final newline, before hashing.

1. State
2. Source
3. Comma-separated addresses
4. Comma-separated resolvers
5. `1` for server FakeDNS or `0` otherwise
6. Comma-separated pools

An empty list contributes an empty line. A compact announcement has only the first
four fields in the table. Verify both the authenticated envelope and the content
digest. Do not mix entries across issuers, devices, generations or profiles.

## Refresh and failure handling

On the ordinary AWG or signed Xray hello send `X-AmneziaGeo-Routes: v1` for a first
load, then the known 64-character revision in the same header. A matching revision
returns the compact announcement. Reuse its body only for the same verified binding.
A client without this header continues to receive the legacy hello.

The personal issuer sends a compact announcement for on-demand delivery and for
inline objects larger than 32 KiB. Fetch a missing body under the same approved
subscription root using the existing device credentials. The path relative to
the root is `/<profile>/<generation>/<route-revision>/routes?format=mixed`.
A successful GET returns the full object and its quoted revision as ETag.
HTTP 412 calls for a fresh signed index. A withdrawn or foreign assignment
cannot use the previous address. A delegated AWG profile waiting for required
network data stays pending. A delegated Xray profile cannot advertise local
server FakeDNS without confirmation from its node.

The agent waits for the required first result before starting the tunnel. A missing
body or a failed download cannot stand for an empty policy. An ordinary refresh
replaces a verified set as a unit. With local routing enabled, the existing
lists and mandatory server restrictions still apply. Switching back to server
routing reuses the saved set. Neither choice edits the server data.
