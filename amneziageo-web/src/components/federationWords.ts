import type { FederationDirection, FederationExchange, FederationLink, FederationRole, ServerSummary } from "@/api/federation"
import type { TextKey } from "@/i18n"

export const federationRoles: Record<FederationRole, TextKey> = {
  amnezia: "federation.amnezia",
  updates: "components.updates",
  subscriptions: "components.subscriptions",
  proxy: "proxies.title",
}

export const federationDirections: Record<FederationDirection, TextKey> = {
  send: "federation.send",
  receive: "federation.receive",
  both: "federation.both",
}

const exchangeErrors = new Map<string, TextKey>([
  ["unauthorized", "federation.exchangeUnauthorized"],
  ["invalid", "federation.exchangeInvalid"],
  ["unavailable", "federation.exchangeUnavailable"],
  ["unreachable", "federation.exchangeUnreachable"],
])

export function federationExchangeStatus(exchange: Pick<FederationExchange, "enabled" | "lastSuccessAt" | "error"> | undefined): TextKey {
  if (!exchange?.enabled) { return "federation.exchangeLegacy" }
  if (exchange.error) { return exchangeErrors.get(exchange.error) ?? "federation.exchangeUnavailable" }
  return exchange.lastSuccessAt ? "federation.exchangeReady" : "outbounds.notChecked"
}

const linkLabels: Record<FederationLink["status"], TextKey> = {
  pending: "outbounds.notChecked",
  online: "federation.online",
  offline: "federation.exchangeUnreachable",
  disabled: "federation.disabled",
  "remote-disabled": "federation.remoteDisabled",
  revoked: "federation.revoked",
  unsupported: "federation.unsupported",
}

export function federationLinkState({ link, exchange }: Pick<ServerSummary, "link" | "exchange">) {
  const revoked = link?.status === "revoked"
  const status = !revoked && link?.enabled === false ? "disabled" : link?.status
  const allowed = status !== "disabled" && status !== "remote-disabled" && !revoked
  return {
    text: status ? linkLabels[status] : federationExchangeStatus(exchange),
    color: status === "online" ? "text-good" : status === "offline" || revoked ? "text-alarm" : "text-muted",
    canEnable: !!link && !revoked,
    canCheck: !!link && status !== "disabled" && !revoked,
    allowed,
  }
}

export function federationPeerPath(serverId: string) {
  return `/routing/channels/peers/${encodeURIComponent(serverId)}`
}
