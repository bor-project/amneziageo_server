import { recheckDns } from "./dns"
import type { RouteLink } from "./routingEntries"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import type { KeyPair, Obfuscation } from "./configs"

export type OutboundKind = "local" | "wg" | "ws" | "xray"

export interface OutboundService { port: number; serverName: string; pin: string }

export interface DiscoveredProxy {
  id: string
  name: string
  transport: string
  host: string
  port: number
  path: string
  compatible: boolean
  reached: boolean | null
}

export interface OutboundDiscovery {
  active: string | null
  legacyActive?: string | null
  checkedUtc: string | null
  fault: string
  offers: DiscoveredProxy[]
}

export interface OutboundProbe {
  isReached: boolean
  falls: number
  at: string
  health?: "unknown" | "healthy" | "degraded" | "unavailable"
  attempts?: number
  missed?: number
  lastSuccess?: string | null
  latencyMilliseconds?: number | null
}

export interface OutboundState {
  hasLink: boolean
  endpoint: string
  lastHandshake: string | null
  rxBytes: number | null
  txBytes: number | null
  isAlive: boolean
  fault: string
  carries: boolean
  probe: OutboundProbe | null
}

export interface Outbound {
  id: number
  parentId?: number | null
  proxyId?: number | null
  xrayPeer?: string | null
  hasProxyToken?: boolean
  service?: OutboundService
  discovery?: OutboundDiscovery
  name: string
  kind: OutboundKind
  position: number
  isEnabled: boolean
  host: string
  port: number
  proxy: string
  publicKey: string
  peerKey: string
  privateKey: string | null
  presharedKey: string | null
  address: string[]
  dns: string[]
  mtu: number
  keepalive: number
  probe: string
  probeEvery: number
  closePrivate: boolean
  mark: number
  table: number
  obfuscation: Obfuscation
  state: OutboundState | null
  createdUtc: string
  updatedUtc: string
}

export interface OutboundDraft {
  name: string
  parentId?: number | null
  proxyId?: number | null
  proxyToken?: string
  service?: OutboundService
  kind: OutboundKind
  isEnabled: boolean
  host: string
  port: number
  proxy: string
  privateKey: string
  peerKey: string
  presharedKey: string
  address: string[]
  dns: string[]
  mtu: number
  keepalive: number
  probe: string
  probeEvery: number
  closePrivate: boolean
  obfuscation: Obfuscation
  balancers?: number[]
  ruleLinks?: RouteLink[]
}

export type TunnelSummary = Pick<Outbound, "id" | "name" | "kind" | "isEnabled" | "probe" | "state">

export function useTunnelSummaries() {
  return useQuery({
    queryKey: ["outbounds", "inventory"],
    queryFn: async ({ signal }) => (await client.get<TunnelSummary[]>("/components/tunnels", { signal })).data,
    refetchInterval: 15000,
  })
}

export function useOutbounds(enabled = true) {
  return useQuery({
    enabled,
    queryKey: ["outbounds"],
    queryFn: async () => (await client.get<Outbound[]>("/outbounds")).data,
    refetchInterval: 15000,
  })
}

interface OutboundProxyChoice {
  id: number
  name: string
  host: string
  port: number
  allowAnonymous: boolean
}

export function useOutboundProxies(host: string, port: number, enabled: boolean) {
  return useQuery({
    queryKey: ["proxies", "outbound", host, port],
    queryFn: async () => (await client.get<OutboundProxyChoice[]>("/outbounds/proxies", { params: { host, port } })).data,
    enabled: enabled && host.trim() !== "" && port >= 1 && port <= 65535,
  })
}

export function useFreshOutbound(enabled: boolean, name: string, kind: OutboundKind) {
  return useQuery({
    queryKey: ["outbounds", "draft", name, kind],
    queryFn: async () =>
      (await client.get<Outbound>(`/outbounds/draft?name=${encodeURIComponent(name)}&kind=${kind}`)).data,
    enabled,
    gcTime: 0,
    staleTime: 0,
  })
}

export function useAddOutbound() {
  return useRefreshing((draft: OutboundDraft) => client.post<Outbound>("/outbounds", draft))
}

export function useChangeOutbound() {
  return useRefreshing(({ id, draft }: { id: number; draft: OutboundDraft }) => client.put<Outbound>(`/outbounds/${id}`, draft))
}

export interface XrayOutboundDraft {
  name: string
  link: string
  peer: string | null
  isEnabled: boolean
  closePrivate: boolean
  probe: string
  probeEvery: number
  dns: string[]
}

export function useSaveXrayOutbound() {
  return useRefreshing(({ id, draft }: { id?: number; draft: XrayOutboundDraft }) =>
    id === undefined ? client.post<Outbound>("/outbounds/xray", draft)
      : client.put<Outbound>(`/outbounds/xray/${id}`, draft))
}

export function useRemoveOutbound() {
  return useRefreshing((id: number) => client.delete(`/outbounds/${id}`))
}

export function useMoveOutbound() {
  return useRefreshing(({ id, up, targetId }: { id: number; up: boolean; targetId?: number }) => client.post(`/outbounds/${id}/move`, { up, targetId }))
}

export function useSwitchOutbound() {
  return useRefreshing(({ id, on }: { id: number; on: boolean }) => client.post(`/outbounds/${id}/switch`, { on }))
}

export function useApplyOutbound() {
  return useRefreshing((id: number) => client.post(`/outbounds/${id}/apply`))
}

export function useProbeOutbound() {
  return useRefreshing((id: number) => client.post(`/outbounds/${id}/probe`))
}

export function useImportOutbound() {
  return useMutation({
    mutationFn: async ({ name, config }: { name: string; config: string }) =>
      (await client.post<Outbound>("/outbounds/import", { name, config })).data,
  })
}

export function useOutboundKeys() {
  return useMutation({
    mutationFn: async () => (await client.post<KeyPair>("/outbounds/keys")).data,
  })
}

export function draftOf(outbound: Outbound): OutboundDraft {
  return {
    name: outbound.name,
    kind: outbound.kind,
    isEnabled: outbound.isEnabled,
    host: outbound.host,
    port: outbound.port,
    parentId: outbound.parentId ?? null,
    proxyId: outbound.proxyId ?? null,
    proxy: outbound.proxy,
    service: outbound.service,
    privateKey: outbound.privateKey ?? "",
    peerKey: outbound.peerKey,
    presharedKey: outbound.presharedKey ?? "",
    address: outbound.address,
    dns: outbound.dns ?? [],
    mtu: outbound.mtu,
    keepalive: outbound.keepalive,
    probe: outbound.probe,
    probeEvery: outbound.probeEvery,
    closePrivate: outbound.closePrivate,
    obfuscation: outbound.obfuscation,
  }
}

function useRefreshing<TArgs, TResult>(call: (args: TArgs) => Promise<TResult>) {
  const queryClient = useQueryClient()

  return useMutation({
    mutationFn: call,
    onSuccess: async () => {
      recheckDns(queryClient)
      await queryClient.invalidateQueries({ queryKey: ["outbounds"] })
      await queryClient.invalidateQueries({ queryKey: ["balancers"] })
      await queryClient.invalidateQueries({ queryKey: ["routing-entries"] })
    },
  })
}
