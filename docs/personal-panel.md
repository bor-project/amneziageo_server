# Personal clients in the panel

Open **Clients** to search owners by name or filter them by template. The blue AmneziaWG
and green Xray badges count the interfaces selected for the owner. The device count
includes prepared devices, even before their first import. Approval requests left over
from previous releases have a separate count.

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
4. Open **Devices**, add a device and give it a unique name within this client.
   Copy the link for this device and deliver it privately to its intended user. Each link
   reserves one slot. Copying requires an approved device, enabled client, published
   subscription and a valid HTTPS address. The **Subscription server** section controls
   the service, addresses, port and certificates.
5. Import the link on that device. The first successful import binds the installation
   and applies its current selection. Check the profile list, last contact, published
   version and version acknowledged by the installation. Add another device for each
   additional installation.

A change to a template applies to every owner using it. The review lists additions, updates and
withdrawals for each installation. The same interface keeps its profile ID across priority changes.
Template-managed AmneziaWG peers also receive their new template settings.
You can rename the client, a device or an individual profile independently. A profile
rename updates the signed index while keeping the profile ID and VPN credentials.
Existing device links survive name and composition changes.

## Change the primary or add a backup

Open **Clients → client → Configurations and priorities**. Choose **Add as backup** to use
the first free backup position. Promoting a backup to primary swaps their positions.
Promoting a neutral profile moves the previous primary to the first free backup position.
You can reassign the priority of a saved interface while its server is offline.
Review the changes and apply them to update the existing subscription.

The assigned profiles section lists the devices that already have a manually assigned
interface. Change its priority there to keep that scope. Selecting the interface in the
common list also assigns it to the client's other eligible devices.

## Assign existing profiles

Upgrading leaves independent profiles in place. To move them, select the local AmneziaWG
and native Xray profiles, choose an existing client and device or create them in the same
review. Check the interfaces, old links, traffic history and additional interfaces that the
device will receive on import. Cancel to leave all records untouched.

- The device can have one profile per interface. An occupied interface, a shared subscription
  URL, an unavailable profile or ambiguous credentials block the assignment.
- Move all inbounds of one native Xray account together. The destination device can have only
  one Xray account on the local server. External panels and accounts with a HWID limit are excluded.
  For several inbounds the review reports a restart of Xray. Confirm during a maintenance
  window because the restart interrupts active connections on this node. A single inbound
  keeps its existing counter identity and does not require this restart.
- Confirmation preserves the VPN credentials and replaces each independent subscription URL
  with access through the device link. The user must import that link to refresh the assigned
  profiles. A previously bound installation can refresh its existing personal subscription.
- Explicitly assigned profiles survive later template changes. Revoking the device withdraws
  them together with the automatic profiles.
- AmneziaWG retains daily traffic history. A single Xray inbound can carry the full account
  total. When several inbounds share an account, only attributable traffic is assigned to
  each profile. The remaining historical total stays with its original account record.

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
  client list open the AmneziaWG tab. Unassigned [subscriptions](subscriptions.md)
  keep their addresses and access checks.

## Panel API

| Request | Scope | Result |
| --- | --- | --- |
| `GET /api/personal` | `state:read` | Templates, available and previously assigned interfaces, owners and device status |
| `POST /api/personal/preview` | `clients:write` | Proposed selection, per-device differences and a confirmation bound to this review |
| `POST /api/personal/apply` | `clients:write` | Same draft plus its confirmation. Returns 204 after the transaction |
| `POST /api/personal/{ownerId}/devices` | `clients:write` | Reserve the named device and return its ID |
| `PUT /api/personal/{ownerId}/devices/{deviceId}` | `clients:write` | Rename a device |
| `PUT /api/personal/{ownerId}/devices/{deviceId}/profiles/{profileId}` | `clients:write` | Rename one personal profile |
| `POST /api/personal/{ownerId}/devices/{deviceId}/invitation` | `clients:write` | A [device invitation](personal-subscriptions.md) in a non-cacheable response |
| `GET /api/personal/adoption` | `clients:write` | Independent profiles and conflicts |
| `POST /api/personal/adoption/preview` | `clients:write` | Review profile assignment and effects on previous access |
| `POST /api/personal/adoption/apply` | `clients:write` | Confirm a reviewed assignment and return the owner and device IDs |
| `PUT /api/interfaces/xray/configurations/{id}/name` | `clients:write` | Rename one standalone Xray configuration with `name` and `previousName` |
| `POST /api/personal/{ownerId}/retry` | `clients:write` | Reconcile the owner's pending assignments |

Device creation and personal renames take `name` and the latest owner `stamp`.
The directory reports `bound` for installations with a saved proof, `invitable` for devices
with their own token, and `adopted` for profiles assigned from independent records.
Revoking access removes the credentials and preserves each manual assignment on its device.
Reapproval issues fresh credentials after enrollment. The device keeps its profile IDs and
the previous file links remain invalid. On upgrade, the server can identify earlier assignments
only where the original member reference is still present.

For assignment, send a `profiles` array with `protocol` and string `id` per record.
Specify `ownerId` or `ownerName` and `deviceId` or `deviceName`. Each name creates a new
record. Only an existing owner can reference an existing device. Send the reviewed request
with its `confirmation` to apply. The preview includes `restartXray` when reporting the impact.
Repeating the same confirmed request returns the saved IDs.

For owner, template and admission changes, use the current settings stamp for edits, or an
empty stamp and a new UUID for creation.
A target combines server UUID, protocol and interface ID. The default template has a null ID.
The draft kind selects the operation.

- `template` supplies the template ID and full selection.
- `owner` supplies the owner ID, name, template ID, device limit, enabled and published flags,
  inclusions and exclusions. Optional `adoptedPriorities` contains the complete list of
  priorities for independently assigned interfaces outside the effective selection.
  Use the same target keys as in `included`. An empty list clears these recommendations.
  Omitting the field preserves existing priorities that still fit the new selection.
- `device` supplies the owner ID, device ID and admission decision.

The server checks the draft and recalculates the review in the write transaction.
A 409 with `personal-stale` requires a new review. A 409 with `personal-changed` requires
reloading the edited settings. Replaying a creation cannot issue a second subscription.
The directory and reviews contain no installation proofs, hardware hashes, credentials
or invitation tokens. See [device access](personal-device-access.md) for admission and recovery.
