# The balancers

A balancer selects from registered linked servers under one name. An ordered routing rule chooses it as its
processing method, then the connection uses a member according to its strategy. Linked-server and balancer names
share a namespace. The settings open on a separate page under **Routing → Balancers**.

## Rights

| Route | Right |
|---|---|
| `GET /api/balancers` | `state:read` |
| `GET /api/balancers/{id}` | `state:read` |
| `GET /api/balancers/draft` | `routing:write` |
| `POST /api/balancers` | `routing:write` |
| `PUT /api/balancers/{id}` | `routing:write` |
| `POST /api/balancers/{id}/switch` | `routing:write` |
| `POST /api/balancers/{id}/move` | `routing:write` |
| `POST /api/balancers/{id}/remove` | `routing:write` |
| `DELETE /api/balancers/{id}` | `routing:write` |

## The settings of a balancer

| Setting | Holds |
|---|---|
| Name | what the rules call the balancer by, up to 32 characters |
| Strategy | Priority, Random, Best, Round Robin, Sticky, Weighted or Least Load |
| Weights | whole numbers from 1 to 100 for members of a Weighted group |
| Linked servers | ordered connections, up to the configured limit (16 by default) |
| DNS | optional default resolvers; empty uses the DNS of the selected linked server |
| On | whether the rules that name the balancer go on the host |

## Member connections

**Add a member** and the selector in an existing row offer the same paths for a connection.
**Primary** reaches the linked VPN server without a proxy. **Proxy** shows the host, port and
transport, omitting the proxy path. A local **Direct** member uses the current host’s internet connection.

The `proxyChoices` object maps member names to choices. Keep only keys for members in this balancer.

| Value | Meaning |
|---|---|
| No entry for the member | Follow the shared path. Existing settings keep this behavior until you select a path. |
| Empty string | Use the primary connection without a proxy. |
| `configured` | Use the WebSocket proxy configured on a `ws` connection. |
| Offer ID | Use a compatible proxy advertised by this linked server. |

Omitting the entire object on update retains the stored choices for members that remain in the group.
A member can use only one path at a time. If two enabled rules or balancers request different explicit
paths for the same connection, the server reports `outbound-proxy-conflict`. Match their choices, set a rule
to **Follow shared path**, or use separate client configurations for independent paths.

## Route DNS

Rules set to **Route DNS** use the balancer’s resolvers when present, otherwise the selected member’s DNS.
**System DNS of this server** uses the current host’s resolvers. Custom DNS settings keep their own resolvers
and any existing per-member overrides. The preview shows the possible DNS addresses for strategies that distribute requests across members.

## Move rules or remove a balancer

Renaming a balancer updates the rules that reference it. In **Use → Rules**, select **×** beside a rule,
choose its new route and save. This changes the route and clears the rule’s previous explicit proxy choice.
The rule keeps its position, filters, enabled state and DNS settings. **Route DNS** follows the new route.

Use `PUT /api/balancers/{id}` with the balancer settings and `ruleLinks` to change individual assignments.
Do not combine `ruleLinks` with the legacy `rules` field. Each change includes the rule ID, its current route
(`fromAction`, `fromOutbound`) and its new route (`action`, `outbound`). Use `out` with a linked server or balancer
name, or `direct` or `block` with an empty outbound. If the current route has changed, reload the rules before retrying.

Use `DELETE /api/balancers/{id}` for an unreferenced balancer. Otherwise, the panel’s **Delete** action asks
for a replacement for every rule, including disabled rules and the default rule if it uses this balancer.
**Confirm** submits `POST /api/balancers/{id}/remove`. For example, if rule 7 is the only rule using
`office`, the following body moves it to the linked server `south` and removes `office` in one transaction.

```json
{
  "ruleLinks": [
    { "id": 7, "fromAction": "out", "fromOutbound": "office", "action": "out", "outbound": "south" }
  ]
}
```

An incomplete set of replacements returns `balancer-in-use`. The server validates all changes before moving
the rules. A successful removal returns HTTP 204.

## The strategies

| API value | How a new flow is assigned |
|---|---|
| `priority` | First available member in configured order. |
| `random` | Uniform random choice among available members. |
| `best` | Lowest measured latency for comparable [probes](outbounds.md#the-probe). Otherwise the first available member. |
| `round-robin` | Cycle through available members in configured order. Each ruleset decision point and DNS sequence has its own cursor. Rebuilding the rule can restart its sequence. |
| `sticky-client` | Assign each client to a position in the ordered group. If that position is down, use the next available one, wrapping at the end. |
| `weighted` | Random choice in proportion to the weights of the available members. |
| `least-load` | Lowest number of active marked connections in the latest complete sample. Ties follow configured order. |

Existing `round` and `sticky` records still load as Priority. Select the new strategy explicitly.
The managed Xray core shares the host network. Existing remote templates without shared socket marks
cannot use the four new strategies. A preview reports an incompatible strategy before application.

### Client affinity

AWG uses the source IP of the tunnel client. The DNS service and the name-based forwarder use the same
source address and group seed. Xray uses the stable client ID for identified users and the inbound ID
for anonymous traffic. Identity is scoped to the current inbound. The local Xray DNS forwarder sees a
shared loopback source, so a DNS request cannot identify the original Xray user. Use common resolvers
for the group when they must be identical across all members.

An outage keeps unaffected positions stable. Reordering, adding or deleting members can reassign
clients when they open new connections.

### Member weights

Send `weights` as an object keyed by member name, for example `{"east": 1, "west": 3}`. This sends
about one quarter of new connections to east and three quarters to west over a large sample. Each
name occurs once in `members`. Missing weights default to 1. An update that omits the object retains
existing weights for remaining members. Sending `{}` resets them. Selecting another strategy clears
them. The routing export preserves the weights.

### Least Load

Linux supplies a single conntrack snapshot for the group. The server counts established TCP connections
and UDP flows with a reply by the routing mark in the low 16 bits. Xray sockets and traffic forwarded
from AWG contribute to the same counters. The sample includes marked local traffic such as DNS probes
until the corresponding conntrack entries expire. Unanswered UDP packets and closed TCP sessions do not count.
The probe cycle checks for changes every five seconds and publishes new rules when the choice changes.
On a missing or incomplete reading the panel shows unavailable metrics and the group uses Priority.
The API returns `state.loadAvailable`, `state.preferred` and `state.members[].connections`.
A missing reading is represented by null. A complete reading can contain a count of zero.

## What carries traffic

The host checks [reachability](outbounds.md#the-probe) through each outbound. If no path is healthy,
the existing degraded AWG fallback may still select an installed tunnel. Without a usable path the rule
holds the traffic. Recovered members rejoin the group on the next policy update.

## What the host takes

Linux saves the selected mark in connection tracking. Xray uses ordered, distinct outbound tags for
Round Robin and weighted choices. The slots point to existing routing marks and do not create extra VPN
tunnels or duplicate the members in storage. Rule-only updates leave established streams on their
chosen path. A new outbound, a larger slot allocation or other changes to the Xray process configuration
can require a core restart. A failed physical link cannot carry an existing stream while it is down.

A linked server can be listed with distinct connection choices. Each peer runs one path at a time.
Independent concurrent paths require different client configurations.

## When a rule stays off the host

| Code | Means |
|---|---|
| `balancer-off` | the balancer is turned off |
| `no-live-member` | nothing the balancer picks from is enabled and answering |

An outbound the panel no longer holds is passed over, and one that is turned off is not picked. Both codes
say the way out is gone rather than the rule is wrong, so the rule drops what it matches until a member
carries again; see the reasons in `rules.md`.

## What the panel shows

Members, strategy and DNS are edited on a separate page. The DNS preview follows the current draft and available
member metadata. Save retains the editor. Close or follow the breadcrumbs to return to the originating list and its filter. A balancer opened from an unfinished rule returns to that retained draft.
