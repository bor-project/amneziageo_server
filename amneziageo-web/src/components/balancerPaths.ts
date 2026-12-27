import type { BalancerDraft } from "@/api/balancers"
import type { Outbound, OutboundKind } from "@/api/outbounds"

export function acceptsProxyChoice(kind: OutboundKind) {
  return kind === "wg" || kind === "ws"
}

export function selectBalancerPath(
  draft: Pick<BalancerDraft, "members" | "proxyChoices">,
  at: number,
  outbound: Pick<Outbound, "name" | "kind">,
  proxy: string,
) {
  const members = [...draft.members]
  members[at] = outbound.name
  const proxyChoices = { ...draft.proxyChoices }
  if (acceptsProxyChoice(outbound.kind)) {
    proxyChoices[outbound.name] = proxy
  } else {
    delete proxyChoices[outbound.name]
  }
  return { members, proxyChoices }
}
