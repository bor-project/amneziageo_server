import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import type { MintedProxyToken } from "./proxyTokens"

export interface ProxyDestination { host: string; port: number; allowAnonymous?: boolean | null }
export interface ProxyTargets { restricted: boolean; destinations: ProxyDestination[]; local?: boolean }

export interface ProxyTargetGrant extends ProxyDestination {
  serverId: string
  address: string
  requireToken?: boolean | null
}

export interface ProxyGrantSummary {
  id: number
  name: string
  udpTargetGrants?: ProxyTargetGrant[]
}

export interface ProxyDraft {
  name: string
  transport: "websocket" | "http" | "quic" | "xhttp"
  host: string
  port: number
  path: string
  listenPort: number
  hosted: boolean
  originHttp: boolean
  useCertificate: boolean | null
  httpMethod: "GET" | "POST"
  protocolVersion: number
  isEnabled: boolean
  allowAnonymous: boolean
  upstreamCredential?: string
  opened: boolean
  certificate: string
  certificateKey: string
  serverName: string
  pin: string
  targets?: ProxyTargets | null
}

export interface TransportProxy extends ProxyDraft {
  id: number
  displayName?: string
  hasUpstreamCredential?: boolean
  legacyConfigId: number | null
  fault: string
  udpTargetGrants?: ProxyTargetGrant[]
}

export function useProxyGrantSummaries() {
  return useQuery({
    queryKey: ["proxies", "udp-grants"],
    queryFn: async ({ signal }) =>
      (await client.get<{ packageProxies: ProxyGrantSummary[] }>("/proxies/udp-grants", { signal })).data,
  })
}

export function useProxies(enabled = true) {
  return useQuery({ enabled, queryKey: ["proxies"], queryFn: async () => (await client.get<TransportProxy[]>("/proxies")).data })
}

export function useProxyDraft(enabled: boolean) {
  return useQuery({ queryKey: ["proxies", "draft"], queryFn: async () => (await client.get<TransportProxy>("/proxies/draft")).data, enabled })
}

export interface ProxySaveDraft extends ProxyDraft {
  keep?: boolean
  createRequestId?: string
  initialTokenName?: string
}

interface SavedProxy {
  proxy: TransportProxy
  initialToken?: MintedProxyToken | null
}

export function useSaveProxy() {
  const query = useQueryClient()
  return useMutation({
    gcTime: 0,
    mutationFn: async ({ id, draft }: { id: number; draft: ProxySaveDraft }): Promise<SavedProxy> => {
      if (id > 0) {
        const { data } = await client.put<TransportProxy>("/proxies/" + id, draft)
        return { proxy: data }
      }
      const { data } = await client.post<TransportProxy | SavedProxy>("/proxies", draft)
      return "proxy" in data ? data : { proxy: data }
    },
    onSuccess: async ({ proxy }) => {
      query.setQueryData<TransportProxy[]>(["proxies"], (previous) => {
        if (previous?.some((item) => item.id === proxy.id)) {
          return previous.map((item) => item.id === proxy.id ? proxy : item)
        }
        return [...(previous ?? []), proxy]
      })
      await query.invalidateQueries({ queryKey: ["proxies"] })
      await query.invalidateQueries({ queryKey: ["panel"] })
    },
  })
}

export function useMoveProxy() {
  const query = useQueryClient()
  return useMutation({
    mutationFn: ({ id, up, targetId }: { id: number; up: boolean; targetId?: number }) => client.post(`/proxies/${id}/move`, { up, targetId }),
    onSuccess: () => query.invalidateQueries({ queryKey: ["proxies"] }),
  })
}

export function useRemoveProxy() {
  const query = useQueryClient()
  return useMutation({ mutationFn: (id: number) => client.delete(`/proxies/${id}`), onSuccess: async () => {
    await query.invalidateQueries({ queryKey: ["proxies"] })
    await query.invalidateQueries({ queryKey: ["templates"] })
    await query.invalidateQueries({ queryKey: ["clients"] })
    await query.invalidateQueries({ queryKey: ["client-config"] })
    await query.invalidateQueries({ queryKey: ["panel"] })
  } })
}
