import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"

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
  sources: string[]
  running: boolean
  last: SyncResult | null
}

export type SyncAction = "run" | { automatic: boolean }

const path = "/client-updates/sync"
const queryKey = ["client-updates", "sync"]

export function useReleaseSync() {
  const cache = useQueryClient()
  const reload = () => cache.invalidateQueries({ queryKey: ["client-releases"] })
  const status = useQuery({
    queryKey,
    queryFn: async ({ signal }) => {
      const current = (await client.get<SyncStatus>(path, { signal })).data
      if (!current.running && cache.getQueryData<SyncStatus>(queryKey)?.running) {
        void reload()
      }
      return current
    },
    refetchInterval: (query) => query.state.data?.running ? 2500 : false,
    refetchOnWindowFocus: true,
  })
  const change = useMutation({
    mutationFn: async (action: SyncAction) => action === "run"
      ? (await client.post<SyncStatus>(path, {}, { timeout: 0 })).data
      : (await client.put<SyncStatus>(path, action)).data,
    onMutate: () => cache.cancelQueries({ queryKey }),
    onSuccess: async (current, action) => {
      await cache.cancelQueries({ queryKey })
      cache.setQueryData(queryKey, current)
      if (action === "run" && !current.running) {
        await reload()
      }
    },
    onError: () => cache.invalidateQueries({ queryKey }),
  })
  return { status, change }
}
