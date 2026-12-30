import type { SubscriptionViews } from "@/api/subscription"

type Choice = keyof SubscriptionViews

export function subscriptionSelection(views: SubscriptionViews, initial: "awg" | "xray", choice: Choice) {
  const order: Choice[] = [choice, initial, "mixed", "awg", "xray"]
  const selected = order.find((key) => views[key]) ?? initial

  function toggle(protocol: "awg" | "xray"): Choice {
    if (selected === protocol) return selected
    const next = selected !== "mixed" ? "mixed" : protocol === "awg" ? "xray" : "awg"
    return views[next] ? next : selected
  }

  return { selected, toggleAwg: toggle("awg"), toggleXray: toggle("xray") }
}
