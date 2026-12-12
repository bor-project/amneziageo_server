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
