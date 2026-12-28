# Personal profiles on linked servers

A **publisher** owns the client, the device approval and the [personal subscription](personal-subscriptions.md).
A **provider** provisions a profile on one of its own AmneziaWG interfaces or native Xray inbounds.
One subscription can combine local profiles with profiles from several providers. Devices
continue to contact the publisher at the same address.

## Allow a publisher to use an interface

1. Pair the two AmneziaGeo servers over HTTPS. Both servers must support personal profiles.
   For the AmneziaGeo server role, enable **From us** on the provider and **To us** on the
   publisher. Save the link settings.
2. On the provider, open the linked publisher in the HTTPS panel. Under **Personal configuration
   management**, choose **Edit**. Select the local interfaces that this publisher may manage.
   Choose **Review changes**, check the server address and the additions and removals, then **Apply**.
3. On the publisher, open **Clients → Templates → Servers and interfaces**. Choose **Refresh
   interfaces** to request the current selection. Pick the interfaces and their priorities, review
   the affected devices and apply. Individual clients can have [exceptions](personal-panel.md).
4. Approve an installation. In **Devices**, check each assigned profile and the queue. The
   publisher can deliver the file once the provider confirms provisioning. The installation
   acknowledges the applied version separately.

Each grant covers one pairing, protocol and interface. Catalog sharing, replicas and subscription
mirrors alone grant no provisioning rights. An external Xray panel cannot be a provider.
The provider uses its own settings for provisioning. The publisher keeps template membership,
display order and recommended priorities. Changing a priority preserves existing access.

## Recover after a failure

The publisher saves work before sending it. A worker runs at startup, on changes and after
a one-minute wait between checks. **Refresh interfaces** also runs a check. A lost reply
leaves the operation queued. After reconnection the provider matches the assignment by
publisher, pairing and profile ID. Repeating an operation for the same generation reuses
its result. Older generations cannot restore revoked access.

An unreachable provider can leave its items pending while other profiles remain available.
Keep the last working file until there is an explicit withdrawal. For a replacement, apply
the withdrawal through the specified generation before importing the newer file. A missing
item or a timeout alone never instructs a device to delete a profile.

## Withdraw access

- To withdraw one device, revoke it on the publisher. The publisher stops serving its files
  immediately and keeps the remote revocation queued until the provider confirms removal.
  Credentials already on the device may still work until the provider applies the change.
- To withdraw one interface from a publisher, clear that interface on the provider, review
  the revocations and apply. The provider queues removal of the affected bindings locally,
  including when the publisher is offline. Check **Pending revocations** on the peer.
- To retire a link, remove the grants and verify cleanup before disconnecting. A network
  interruption alone does not revoke a tunnel. Removing the outgoing catalog direction
  retires its grants. A new pairing requires explicit grants again.

## API and data boundaries

| Request | Access | Purpose |
| --- | --- | --- |
| `GET /api/federation/peers/{serverId}/personal` | HTTPS, `access:write`, `routing:write`, `clients:write` | Read the local selection, pairing time, revision and pending count |
| `PUT /api/federation/peers/{serverId}/personal` | Same as GET | Submit the full selection with the pairing time and revision from GET |
| `POST /api/personal/refresh` | `clients:write` | Refresh catalogs and retry queued operations |
| `POST /api/federation/exchange/personal` | HTTPS and a signed request from the paired server | Request a catalog, create, update, revoke or read a file |

Reload and review the selection after a stale edit. A grant cannot delegate another provider's
interfaces. The command carries an opaque profile ID, generation, protocol, interface ID and
grant ID. Owner names, hardware identifiers, installation proofs and subscription credentials
stay on the publisher.

The signed exchange binds responses to the request and current pairing. The provider encrypts
each response for the request. The publisher caches catalog metadata and retrieves file contents
only for the current subscription request. It rechecks admission, pairing and generation before
delivery. Delegated bindings are excluded from standalone exports and independent subscriptions.
