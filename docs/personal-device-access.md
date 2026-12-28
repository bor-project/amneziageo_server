# Personal device access

The server keeps one personal subscription per owner. The services below handle device admission
and local membership. The [personal feed](personal-subscriptions.md) publishes a signed version
for each device. Use the [personal client panel](personal-panel.md) for templates and device decisions.
Existing [subscription URLs](subscriptions.md)
keep their previous format and permissions.

## Admission

`PersonalDeviceRegistry.RequestAsync` takes the subscription token, the stable `X-Hwid` value,
an installation key and a display name. The installation generates 32 random bytes once, stores
them in protected local storage and sends the lowercase hex representation only to the publisher
over an authenticated encrypted connection. Keep the installation key out of URLs and logs.

The server checks the token fingerprint and matches both the installation and the hardware
fingerprints within the owner. It stores a device name and last contact time. Repeating the
request keeps the original name and device ID. A different installation key for the same HWID,
or a different HWID for a registered key, is rejected. A lost installation key requires a new
enrolment decision. Automatic replacement is disabled.

| Result | Meaning |
| --- | --- |
| Denied | Invalid credentials, changed binding or registration unavailable |
| Pending | A new installation awaits explicit approval |
| LimitReached | The owner has no free device slots |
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
Approval checks the limit inside the write transaction. Only allowed devices count.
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
- Reapproval preserves the profile ID. The server retires outstanding old bindings before
  issuing replacements for the same device and protocol. A complete device revocation
  followed by approval generates fresh VPN credentials.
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
