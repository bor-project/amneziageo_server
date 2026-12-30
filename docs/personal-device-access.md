# Personal device access

The server keeps one personal subscription per owner. The services below handle device admission
and local membership. The [personal feed](personal-subscriptions.md) publishes a signed version
for each device. Use the [personal client panel](personal-panel.md) for templates and device decisions.
Upgrading the database preserves existing [subscription URLs](subscriptions.md).

[Connection access](connection-access.md) can also restrict an individual tunnel. Unbinding
that tunnel leaves device approval for the personal subscription unchanged.
An administrator can explicitly [assign independent profiles](personal-panel.md#assign-existing-profiles)
to a device. Check the effect on each previous URL in the review.

## Admission

Create and name the device in the panel before handing out a link.
`PersonalDeviceRegistry.PrepareAsync` reserves an approved slot and generates a separate
invitation token. The server stores its fingerprint and an encrypted copy scoped to that device.
Automatic profile creation waits for the first successful import. Existing profiles can be
assigned to the prepared device before that import.

`PersonalDeviceRegistry.RequestAsync` takes the device token, the stable `X-Hwid` value,
an installation key and, on explicit import, a display name. The installation generates 32 random bytes once, stores
them in protected local storage and sends the lowercase hex representation only to the publisher
over an authenticated encrypted connection. Keep the installation key out of URLs and logs.

The first valid index request with a name binds the prepared device to the installation and
hardware fingerprints. Concurrent claims for a single link have only one winner. The panel
name takes precedence over the submitted name. Further requests must match both fingerprints.
An installation key and a HWID can each belong to only one device of the same owner.
Revocation keeps the binding, so a lost key cannot be replaced by reusing the invitation.

The older owner token remains valid only for installations already bound with that token,
including requests waiting for approval before the upgrade. A new installation cannot
create a device or a pending request through either kind of link.

| Result | Meaning |
| --- | --- |
| Denied | Invalid credentials, changed binding or registration unavailable |
| Pending | An earlier installation still awaits explicit approval |
| Allowed | The installation has permission to request its own ready profiles |
| Unpublished | The publisher has paused delivery |
| Blocked | The owner is disabled |
| Revoked | The administrator has withdrawn this installation's access |

The admission result alone grants no credentials. Check the owner, publication, device,
profile generation and confirmed provisioning again when preparing a response. An individual
hello ticket remains scoped to its original configuration.

## Changes and retries

`PersonalAccessManager` serializes administrative changes in the server process.
`PersonalAccessPolicy` commits the access decision and pending assignments together.
Preparation and approval check the limit inside the write transaction.
Approved devices count immediately, including unused invitations. Revocation frees a slot.
A zero limit means unlimited devices. Publication can be paused independently of active tunnels.
Disabling the owner revokes local and remote assignments while retaining individual approval decisions.

Each local operation uses a new scope. The server matches the assignment to its persistent
federation identity. A [separate queue](personal-federation.md) tracks operations on linked servers
until the provider confirms them.
`PendingLocal` counts only operations that still need confirmation from this server.

- AmneziaWG allocates a separate client, address and keys per device and interface. The client
  and binding are stored in the same transaction. Retries reuse the allocation.
- Native Xray uses one account per device on the local instance and one binding per inbound.
  Removing the last binding removes the account. Individual inbound changes preserve the
  other bindings. External panels do not take part in provisioning.
- A revocation immediately removes permission to deliver a profile. Its binding remains
  available for cleanup until the local engine confirms removal. Access already copied to a
  device may continue until the engine applies the change.
- Reapproval restores access for the same installation. For interfaces still selected by
  the owner, the server reuses the profile ID and issues fresh VPN credentials after retiring
  old bindings. A withdrawn assignment outside that selection stays withdrawn. Reapproval
  never restores the old standalone link.
- `PersonalAccessWorker` resumes pending local changes on startup. A failed operation signals
  the worker. Further attempts use increasing delays up to one minute.

Personal participants are excluded from standalone client exports, legacy subscription
selection and replica grants. Runtime synchronization still sees all participants on an
interface. Existing standalone clients keep their management and export paths.

## Verification

Run the server tests matching `PersonalAccessTests`, `PersonalAwgProvisionerTests`,
`PersonalXrayProvisionerTests` and `PersonalSubscriptionMigrationTests`. Set
`XRAY_TEST_EXECUTABLE` to the local Xray executable for the native membership check.
The mixed-device tests use a simulated network host. The native check exercises local Xray
membership and the control interface. End-to-end tunnel traffic requires client acceptance tests.
