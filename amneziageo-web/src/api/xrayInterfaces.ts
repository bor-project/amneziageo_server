import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import { scopes } from "./scopes"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

export interface XrayFields {
  name: string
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
}

export type XrayAction = "create" | "attach" | "manage" | "edit" | "switch" | "detach" | "delete"

export interface XrayInterface {
  id: string
  panelId: string
  inboundId: number | null
  tag: string
  name: string
  mode: "available" | "observed" | "managed"
  protocol: string | null
  transport: string | null
  security: string | null
  listen: string | null
  port: number | null
  enabled: boolean | null
  canEdit: boolean
  canControl: boolean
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
  address: string | null
  coreState: "running" | "stop" | "error" | "unknown" | null
  problem: string | null
  canCreate: boolean
  items: XrayInterface[]
  available: XrayInterface[]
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

export function useXrayInterfaces() {
  const user = useAppSelector((state) => state.auth.user)
  const manager = holds(user, scopes.manageInterfaces)
  return useQuery({
    queryKey: [...queryKey, manager],
    queryFn: async ({ signal }) => (await client.get<XrayInterfaceList>(path, { signal, timeout: 25000 })).data,
    retry: false,
  })
}

export function useXrayPreview() {
  return useMutation({
    gcTime: 0,
    mutationFn: async (request: XrayInterfaceRequest) =>
      (await client.post<XrayInterfacePreview>(path + "/preview", request, operationOptions)).data,
  })
}

export function useXrayApply() {
  const cache = useQueryClient()
  return useMutation({
    gcTime: 0,
    mutationFn: async (request: XrayInterfaceRequest) =>
      (await client.post<OperationResult>(path + "/apply", request, operationOptions)).data,
    onSettled: async () => { await cache.invalidateQueries({ queryKey }) },
  })
}

export function useXrayRetry() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async (id: string) =>
      (await client.post<OperationResult>(path + "/" + id + "/retry", null, operationOptions)).data,
    onSettled: async () => { await cache.invalidateQueries({ queryKey }) },
  })
}
