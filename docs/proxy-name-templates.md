# Name templates

The panel's **Settings → Data and templates → Name templates** page has separate
templates for [configurations](clients.md), proxies and personal subscriptions.
Each installed panel component provides its own field and preview. Substitutions in
braces are case-insensitive. Templates take up to 128 characters on one line.
The panel rejects unknown substitutions and control characters.

## Personal subscriptions

The default template is `{HOST}-{CLIENT}`. The following substitutions are available.

| Substitution | Value |
| --- | --- |
| `{HOST}` | First subscription domain, first panel domain or request host, in that order |
| `{CLIENT}` | Name of the client that owns the subscription |
| `{ID}` | Public ID of the owner |

The subscription URL and its access token are independent of the displayed name.
An empty result uses the client name, then the public ID. The title is limited to
128 UTF-16 code units and preserves surrogate pairs. The global **Subscription name**
in [Subscriptions](subscriptions.md) still applies to existing legacy feeds.

`GET /api/panel/subscription-names` returns the publisher host, the example name
`client` and a fixed example ID. The preview never reads a customer's records.
`GET /api/panel` includes `subscriptionNameTemplate`. Omitting it from
`PUT /api/panel` preserves the stored value. An empty string restores the default.

## Proxies

The proxy template uses:

| Substitution | Value |
| --- | --- |
| `{HOST}` | Public proxy host, or the hello request host for a legacy empty host |
| `{PROXY}` | Stored proxy name |
| `{TRANSPORT}` | `websocket`, `http`, or `quic` |
| `{ID}` | Proxy ID |
| `{PORT}` | Public proxy port |
| `{PATH}` | Proxy path without surrounding slashes |

For example, `{HOST}-{TRANSPORT}-{PROXY}` produces
`cdn.example-http-office` for an HTTP proxy named `office` at `cdn.example`.
An empty substitution drops the following separator using the same rules as
client configuration names. An empty result uses the original proxy name.
Published names are limited to 64 UTF-16 code units for compatibility with
existing clients; truncation preserves surrogate pairs.

The default is `{PROXY}-{HOST}-{TRANSPORT}`. A new record starts with the name
`proxy`. A stored name is required and must be unique within its transport.
The mask supplies the display name in the panel list and the `name` in both
hello catalogs. The saved name is still the value of `{PROXY}`. Credentials,
listener settings and catalog IDs remain associated with the same record.

`GET /api/panel` includes `proxyNameTemplate`.
`PUT /api/panel` accepts the field; omission preserves the saved value for older
callers, and an explicit empty string resets the default.
`GET /api/panel/proxy-names` returns public preview values using the existing
`NameSample` shape. These routes retain the panel's existing permissions:
`state:read` for reading and `access:write` for saving.
