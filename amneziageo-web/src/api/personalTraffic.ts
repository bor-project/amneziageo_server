import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import type { Target } from "./personal"
import type { TrafficLimits } from "./trafficLimits"

export interface TrafficRow {
  scope: "owner" | "device" | "profile"
  id: string
  name: string
  deviceId: string | null
  serverId: string | null
  protocol: Target["protocol"] | null
  interfaceId: string | null
  uploadBytes: number
  downloadBytes: number
  updatedUtc: string | null
  error: string
  editable: boolean
  stamp: string
  limits: TrafficLimits | null
  usedBytes: number
  remainingBytes: number | null
}

export type LegacyXray = Pick<TrafficRow, "name" | "uploadBytes" | "downloadBytes">

export type TrafficRange = { from?: string; to?: string }
type TrafficWrite = { action: "reset"; row: TrafficRow } | { action: "save"; row: TrafficRow; limits: TrafficLimits }

function trafficPath(ownerId: string) {
  return `/personal/${encodeURIComponent(ownerId)}/traffic`
}

export function usePersonalTraffic(ownerId: string, range: TrafficRange | null) {
  return useQuery({
    queryKey: ["personal", "traffic", ownerId, range],
    queryFn: async ({ signal }) => {
      const result = await client.get<{ rows: TrafficRow[]; legacyXray?: LegacyXray[] }>(trafficPath(ownerId), { signal, params: range })
      return result.data
    },
    enabled: range !== null,
    refetchOnWindowFocus: true,
    refetchInterval: 60_000,
    staleTime: 0,
    retry: false,
  })
}

export function trafficIdentity(row: TrafficRow) {
  const { scope, id, stamp } = row
  return { scope, id, stamp }
}

export function useTrafficWrite(ownerId: string) {
  const cache = useQueryClient()
  const path = trafficPath(ownerId)
  return useMutation({
    mutationFn: async (command: TrafficWrite) => {
      const identity = trafficIdentity(command.row)
      if (command.action === "reset") await client.post(path + "/reset", identity)
      else await client.put(path, { ...identity, limits: command.limits })
    },
    onSettled: () => cache.invalidateQueries({ queryKey: ["personal", "traffic", ownerId] }),
  })
}
