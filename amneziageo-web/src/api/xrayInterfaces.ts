import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import { scopes } from "./scopes"
import type { XrayStatus } from "./xray"
import { readXrayJson, stringifyXrayJson } from "./xrayJson"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

export interface XrayHostOptions {
  security: "same" | "reality"
  sni: string
  host: string
  path: string
  fingerprint: string
  alpn: string
  addressSni: boolean
  emptySni: boolean
}

export interface XrayHostGroup {
  id: string
  addresses: string[]
  port: number
  disabled: boolean
  hidden: boolean
  sortOrder: number
  remark: string
  options: XrayHostOptions | null
}

export interface XrayFields {
  name: string
  protocol: string
  transport: string
  security: string
  flow: string
  listen: string
  port: number
  host: string
  path: string
  mode: string
  target: string
  serverNames: string[]
  shortIds: string[]
  privateKey: string | null
  publishedHost: string
  publishedPort: number | null
  xhttpSettings?: Record<string, unknown> | null
  realitySettings?: Record<string, unknown> | null
  sniffing?: Record<string, unknown> | null
  sockopt?: Record<string, unknown> | null
  publishedVariants?: XrayHostGroup[] | null
  subSortIndex?: number
  excludeFromSubscription?: boolean
}

export type XrayAction = "create" | "edit" | "switch" | "detach" | "delete"

export interface XrayInterface {
  id: string
  panelId: string
  inboundId: number | null
  tag: string
  name: string
  mode: "observed" | "managed"
  protocol: string | null
  transport: string | null
  security: string | null
  listen: string | null
  port: number | null
  enabled: boolean | null
  canEdit: boolean
  canDelete: boolean
  publishedHost: string
  publishedPort: number | null
  revision: string | null
  fields: XrayFields | null
  hasPrivateKey: boolean
  clients: number | null
  pendingAction: string | null
  operationError: string | null
}

interface XrayInterfaceList {
  panelId: string | null
  coreState: XrayStatus["coreState"] | null
  problem: string | null
  canCreate: boolean
  items: XrayInterface[]
}

export interface XrayInterfaceRequest {
  id: string
  action: XrayAction
  panelId: string
  inboundId?: number | null
  fields?: XrayFields
  enabled?: boolean
  originalRevision?: string | null
  revision?: string
}

export interface XrayInterfacePreview {
  revision: string
  name: string
  clients: number
  activeClients: number
  dependencies: { fallBacks: boolean; hosts: boolean; rules: boolean }
  changes: ("binding" | "name" | "listen" | "transport" | "reality" | "publication" | "management" | "state")[]
  blocked: string | null
}

interface OperationResult {
  state: "saved" | "recorded" | "pending"
  code: string | null
  id: string
}

const path = "/interfaces/xray"
const queryKey = ["xray", "interfaces"]
const operationOptions = { timeout: 60000 }
const jsonOptions = { ...operationOptions, headers: { "Content-Type": "application/json" } }

export function useXrayInterfaces() {
  const user = useAppSelector((state) => state.auth.user)
  const manager = holds(user, scopes.manageInterfaces)
  return useQuery({
    queryKey: [...queryKey, manager],
    queryFn: async ({ signal }) => (await client.get<XrayInterfaceList>(path, {
      signal, timeout: 25000,
      transformResponse: readXrayJson,
    })).data,
    retry: false,
  })
}

export function useXrayPreview() {
  return useMutation({
    gcTime: 0,
    mutationFn: async (request: XrayInterfaceRequest) =>
      (await client.post<XrayInterfacePreview>(path + "/preview", stringifyXrayJson(request), jsonOptions)).data,
  })
}

export function useXrayApply() {
  const cache = useQueryClient()
  return useMutation({
    gcTime: 0,
    mutationFn: async (request: XrayInterfaceRequest) =>
      (await client.post<OperationResult>(path + "/apply", stringifyXrayJson(request), jsonOptions)).data,
    onSettled: async () => { await cache.invalidateQueries({ queryKey: ["xray"] }) },
  })
}

export function useXrayRetry() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async (id: string) =>
      (await client.post<OperationResult>(path + "/" + id + "/retry", null, operationOptions)).data,
    onSettled: async () => { await cache.invalidateQueries({ queryKey: ["xray"] }) },
  })
}
