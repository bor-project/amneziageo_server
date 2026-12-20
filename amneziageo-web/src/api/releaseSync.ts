import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { releaseRoad } from "./clientUpdates"

export interface GitHubSource {
  url: string
  stable: boolean
  beta: boolean
  isDefault?: boolean
  automatic?: boolean | null
}

export interface SyncResult {
  downloaded: number
  skipped: number
  conflicts: number
  failed: number
  conflictIds: string[]
  failedIds: string[]
}

export interface SyncStatus {
  automatic: boolean
  linkedOnly: boolean
  sources: string[]
  github: GitHubSource[]
  available: boolean
  preset?: { source: GitHubSource; automatic: boolean }
  running: boolean
  last: SyncResult | null
}

export type SyncAction = "run" | "defaults" | "restore" | { automatic: boolean; linkedOnly?: boolean; github?: GitHubSource[] }

const queryKey = ["client-updates", "sync"]

export function useReleaseSync() {
  const cache = useQueryClient()
  const { http, base } = releaseRoad()
  const path = `${base}/sync`
  const reload = () => Promise.all([
    cache.invalidateQueries({ queryKey: ["client-releases"] }),
    cache.invalidateQueries({ queryKey: base ? ["client-updates"] : ["updates-status"], exact: true }),
  ])
  const status = useQuery({
    queryKey,
    queryFn: async ({ signal }) => {
      const current = (await http.get<SyncStatus>(path, { signal })).data
      if (!current.running && cache.getQueryData<SyncStatus>(queryKey)?.running) {
        void reload()
      }
      return current
    },
    refetchInterval: (query) => query.state.data?.running ? 2500 : false,
    refetchOnWindowFocus: true,
  })
  const change = useMutation({
    mutationKey: ["settings", "updates"],
    mutationFn: async (action: SyncAction) => {
      if (typeof action === "object") {
        return (await http.put<SyncStatus>(path, action)).data
      }
      const target = action === "run" ? path : `${path}/${action}`
      return (await http.post<SyncStatus>(target, {}, { timeout: 0 })).data
    },
    onMutate: () => cache.cancelQueries({ queryKey }),
    onSuccess: async (current, action) => {
      await cache.cancelQueries({ queryKey })
      cache.setQueryData(queryKey, current)
      if (action === "defaults" || action === "restore" || (action === "run" && !current.running)) {
        await reload()
      }
      if (base && (action === "defaults" || action === "restore")) {
        await cache.invalidateQueries({ queryKey: ["services"] })
      }
    },
    onError: () => cache.invalidateQueries({ queryKey }),
  })
  return { status, change }
}
