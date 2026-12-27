import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"

export interface XrayConnection {
  url: string | null
  hasToken: boolean
  sharedNetwork: boolean
}

export interface XrayStatus {
  panelVersion: string
  coreVersion: string
  coreState: "running" | "stop" | "error" | "unknown"
  capabilities: {
    inbounds: boolean
    hosts: boolean
    inboundClients: boolean
    clientDirectory: boolean
    createInbounds: boolean
    manageInbounds: boolean
    manageClients: boolean
    restartCore: boolean
    clientLinks: boolean
    sharedRouting: boolean
  }
}

const path = "/xray/3x-ui"
const settingsKey = ["xray", "settings"]
const statusKey = ["xray", "status"]

export function useXraySettings() {
  return useQuery({
    queryKey: settingsKey,
    queryFn: async () => (await client.get<XrayConnection>(path)).data,
  })
}

export function useXrayStatus(enabled: boolean) {
  return useQuery({
    queryKey: statusKey,
    queryFn: async () => (await client.get<XrayStatus>(path + "/status")).data,
    retry: false,
    enabled,
  })
}

export function putXrayConnection(url: string, token: string, sharedNetwork: boolean) {
  return client.put<XrayStatus>(path, { url, token, sharedNetwork }, { timeout: 20000 })
}

export function useDisconnectXray() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async (_target: null) => { await client.delete(path) },
    onSuccess: async () => {
      await cache.cancelQueries({ queryKey: statusKey })
      cache.setQueryData<XrayConnection>(settingsKey, { url: null, hasToken: false, sharedNetwork: false })
      cache.removeQueries({ queryKey: statusKey })
      await Promise.all([
        cache.invalidateQueries({ queryKey: ["xray", "interfaces"] }),
        cache.invalidateQueries({ queryKey: ["components"] }),
      ])
    },
  })
}
