import type { SyncItem } from "@/api/releaseSync"
import type { Text, TextKey } from "@/i18n"

export function failureWords(code: string): [TextKey, TextKey] {
  switch (code) {
    case "http-401": case "http-403": return ["sync.denied", "sync.deniedAdmin"]
    case "http-404": return ["sync.missing", "sync.missingAdmin"]
    case "http-429": return ["sync.limited", "sync.limitedAdmin"]
    case "timeout": case "http-408": case "http-504": return ["sync.timeout", "sync.timeoutAdmin"]
    case "invalid": return ["sync.invalid", "sync.invalidAdmin"]
    case "download": return ["sync.download", "sync.downloadAdmin"]
    case "conflict": return ["clientUpdates.syncConflict", "clientUpdates.syncConflictAdmin"]
    default: return ["sync.unavailable", "sync.unavailableAdmin"]
  }
}

export function syncTime(value: string | null, language: string) {
  if (!value) return "—"
  const time = new Date(value)
  return isNaN(time.getTime()) ? "—" : time.toLocaleString(language)
}

export function issueDetails(t: Text, language: string, item: SyncItem, name: string, code: string) {
  const [message, advice] = failureWords(code)
  const http = /^http-([1-5]\d\d)$/.exec(code)
  const failure = http ? "HTTP " + http[1]
    : ["unavailable", "invalid", "timeout", "conflict", "download"].includes(code) ? code : ""
  const channel = item.channel?.toLowerCase()
  const operation = item.stage === "download" || code === "download" ? t("sync.downloading")
    : code === "conflict" ? t("sync.verifying") : t("sync.catalog")
  const text = t(message, { count: item.last?.conflicts || 1 })
  const details = [
    t("clientUpdates.syncTitle"),
    text,
    [syncTime(item.lastAttempt, language), name, channel === "stable" ? "Stable" : channel === "beta" ? "Beta" : ""].filter(Boolean).join(" · "),
    [operation, failure].filter(Boolean).join(" · "),
    t(advice),
  ]
  return { text, details: details.join("\n") }
}
