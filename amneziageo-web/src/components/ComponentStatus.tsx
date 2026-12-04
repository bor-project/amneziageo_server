import type { ComponentState } from "@/api/components"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

const words: Record<ComponentState, TextKey> = {
  running: "components.running",
  stopped: "components.stopped",
  "not installed": "components.notInstalled",
  unknown: "components.unknown",
}

export function ComponentStatus({ state }: { state: ComponentState }) {
  const t = useText()

  return <span className={state === "running" ? "text-good" : "text-muted"}>{t(words[state])}</span>
}
