# Personal clients in the panel

Open **Clients** to search owners by name or filter them by template. The blue AmneziaWG
and green Xray badges count the interfaces each approved installation will receive.
The device count includes approved installations. Pending requests have a separate count.

## Traffic and limits

Open **Clients → client → Traffic** to see upload, download and total bytes grouped by
device or by assigned interface. The date range includes both dates in UTC. The history
filter leaves the quota period unchanged. Set independent limits on the owner, a device
or a profile. The assignment view groups the same usage across devices.

`GET /api/personal/{ownerId}/traffic` accepts optional `from` and `to` dates.
Reading requires state access. To edit, use client administration rights and send
`scope` (`owner`, `device` or `profile`), `id`, the latest `stamp` and `limits` to
`PUT` on the same path. Send just the first three fields to `POST .../traffic/reset`.
Reload on a revision conflict. A reset changes the selected quota baseline and keeps
the recorded history and other policies.

## Set up the first subscription

1. Open **Clients → Templates** and choose **Servers and interfaces** on a template or the default row.
   Select local or [granted remote interfaces](personal-federation.md) and their recommended priorities.
   A neutral priority leaves the choice to the application. Review the affected devices and apply
   the change.
2. Use **+** on the Clients tab. Enter a name, choose the template and optionally limit the
   number of approved devices. Zero means unlimited. Use the interface checkboxes for exceptions.
   Restoring the template removes all individual additions, priority overrides and exclusions.
3. Save, review the resulting selection and confirm. Canceling the review leaves the stored
   template, owner and assignments unchanged.
4. Open the client's **Subscription** and copy the link. Treat it as a credential. The
   **Subscription server** section controls the service, addresses, port and certificates.
   Copying requires an enabled client, published subscription and a valid HTTPS address.
5. Approve the installation request in **Devices**. Check the per-device profile list, last contact,
   version published by the server and version acknowledged by that installation.

A change to a template applies to every owner using it. The review lists additions, updates and
withdrawals for each installation. The same interface keeps its profile ID across priority changes.
Changing the template of an existing AmneziaWG peer also applies its new template settings.
The existing subscription link survives name and composition changes.

## Access and delivery

- Pausing publication stops delivery. Disabling the owner withdraws access for all devices and
  preserves individual admission decisions. Revoking a device affects that device alone.
- The queue shows unfinished operations. Retry after restoring the service. An unfinished
  revocation remains visible until the responsible server confirms it. Previous credentials may
  still work on the node during cleanup.
- A successful save records the assignments. An installation reports its applied version
  separately. A device can still be waiting for a refresh or an acknowledgement.
- Use **Refresh interfaces** to update the selection and retry pending work on linked servers.
  New selections require an available interface and an explicit grant for each remote target.
  Existing unavailable targets can be retained or removed. Active-profile reports require client support.
- Independent records remain under **AmneziaWG** and **Xray**. Links to the old filtered
  client list open the AmneziaWG tab. Existing [subscription formats](subscriptions.md)
  keep their addresses and access checks.

## Panel API

| Request | Scope | Result |
| --- | --- | --- |
| `GET /api/personal` | `state:read` | Templates, available and previously assigned interfaces, owners and device status |
| `POST /api/personal/preview` | `clients:write` | Proposed selection, per-device differences and a confirmation bound to this review |
| `POST /api/personal/apply` | `clients:write` | Same draft plus its confirmation. Returns 204 after the transaction |
| `POST /api/personal/{ownerId}/invitation` | `clients:write` | A [personal invitation](personal-subscriptions.md) in a non-cacheable response |
| `POST /api/personal/{ownerId}/retry` | `clients:write` | Reconcile the owner's pending assignments |

The panel uses a current settings stamp for edits, or an empty stamp and a new UUID for creation.
A target combines server UUID, protocol and interface ID. The default template has a null ID.
The draft kind selects the operation.

- `template` supplies the template ID and full selection.
- `owner` supplies the owner ID, name, template ID, device limit, enabled and published flags,
  inclusions and exclusions.
- `device` supplies the owner ID, device ID and admission decision.

The server checks the draft and recalculates the review in the write transaction.
A 409 with `personal-stale` requires a new review. A 409 with `personal-changed` requires
reloading the edited settings. Replaying a creation cannot issue a second subscription.
The directory and reviews contain no installation proofs, hardware hashes, credentials
or invitation tokens. See [device access](personal-device-access.md) for admission and recovery.
