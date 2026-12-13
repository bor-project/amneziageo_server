import type { SyncAction, SyncStatus } from "@/api/releaseSync"

export function releaseSyncState(status: SyncStatus, pending: SyncAction | undefined, locked: boolean) {
  const running = status.running || pending === "run"
  const saving = pending !== undefined && pending !== "run"
  const available = !locked && !running && !saving
  const sources = [...new Set(status.sources)]
  const mayRun = available && sources.length > 0
  return {
    sources,
    running,
    saving,
    mayRun,
    mayChange: mayRun || (available && status.automatic),
    last: running ? null : status.last,
  }
}

const installer = /^v\d+(\.\d+){3}(-(beta|test)\.\d+)?:amneziageo[-_.\da-z]+\.(apk|deb|exe)$/i
const authority = /^(?:[a-z\d.-]+|\[[a-f\d:]+\])(?::\d{1,5})?$/i

export function syncAdvice(advice: string, ids: string[], sources: string[]) {
  const details = ids.filter((id) => installer.test(id) || (sources.includes(id) && authority.test(id)))
  return [advice, ...new Set(details)].join("\n")
}
