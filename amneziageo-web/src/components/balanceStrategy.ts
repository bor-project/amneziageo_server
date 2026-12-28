import type { BalanceStrategy, BalancerDraft } from "@/api/balancers"
import type { TextKey } from "@/i18n"

export const balanceLabels = {
  priority: "balancers.priority",
  random: "balancers.random",
  best: "balancers.best",
  "round-robin": "balancers.roundRobin",
  "sticky-client": "balancers.stickyClient",
  weighted: "balancers.weighted",
  "least-load": "balancers.leastLoad",
} as const satisfies Record<BalanceStrategy, TextKey>

export function balanceLabel(strategy: string): TextKey {
  if (strategy === "round" || strategy === "sticky") { return balanceLabels.priority }
  return Object.hasOwn(balanceLabels, strategy) ? balanceLabels[strategy as BalanceStrategy] : "outbounds.unknown"
}

type Members = Pick<BalancerDraft, "members" | "weights">

export function memberWeight(group: Pick<Members, "weights">, name: string) {
  return group.weights && Object.hasOwn(group.weights, name) ? group.weights[name] : 1
}

export function validWeight(value: number) {
  return Number.isInteger(value) && value >= 1 && value <= 100
}

export function savedWeights(group: Members & Pick<BalancerDraft, "strategy">) {
  if (group.strategy !== "weighted") { return {} }
  return Object.fromEntries(group.members.map((name) => [name, memberWeight(group, name)]))
}
