import type { Outbound } from "@/api/outbounds"
import { kindKey } from "@/components/routeKind"
import type { Text } from "@/i18n"

export function connectionRoot(outbound: Outbound, all: Outbound[]): Outbound {
  return all.find((one) => one.id === outbound.parentId) ?? outbound
}

export function connectionsOf(root: Outbound, all: Outbound[]): Outbound[] {
  return [root, ...all.filter((one) => one.parentId === root.id)]
}

export function connectionCaption(t: Text, outbound: Outbound): string {
  const name = outbound.parentId == null ? t("outbounds.mainConnection") : outbound.name
  return name + " · " + t(kindKey(outbound.kind))
}

export function connectionEdit(id: number): string {
  return "/routing/channels/" + id + "/edit"
}
