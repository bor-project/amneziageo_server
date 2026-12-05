import type { FederationDirection, FederationRole } from "@/api/federation"
import type { TextKey } from "@/i18n"

export const federationRoles: Record<FederationRole, TextKey> = {
  amnezia: "federation.amnezia",
  updates: "components.updates",
  subscriptions: "components.subscriptions",
}

export const federationDirections: Record<FederationDirection, TextKey> = {
  send: "federation.send",
  receive: "federation.receive",
  both: "federation.both",
}

export function federationPeerPath(serverId: string) {
  return `/routing/channels/peers/${encodeURIComponent(serverId)}`
}
