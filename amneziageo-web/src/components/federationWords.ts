import type { FederationDirection, FederationExchange, FederationRole } from "@/api/federation"
import type { TextKey } from "@/i18n"

export const federationRoles: Record<FederationRole, TextKey> = {
  amnezia: "federation.amnezia",
  updates: "components.updates",
  subscriptions: "components.subscriptions",
  configs: "components.configs",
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

export function federationExchangeStatus(exchange: FederationExchange | undefined): TextKey {
  if (!exchange?.enabled) { return "federation.exchangeLegacy" }
  if (exchange.error) { return exchangeErrors.get(exchange.error) ?? "federation.exchangeUnavailable" }
  return exchange.lastSuccessAt ? "federation.exchangeReady" : "outbounds.notChecked"
}

export function federationPeerPath(serverId: string) {
  return `/routing/channels/peers/${encodeURIComponent(serverId)}`
}
