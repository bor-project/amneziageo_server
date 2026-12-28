import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import { copyText } from "@/qr"

export interface Target {
  serverId: string
  protocol: "awg" | "xray"
  interfaceId: string
}

export interface Endpoint extends Target {
  server: string
  name: string
  transport: string
  available: boolean
  local: boolean
}

export interface Selection extends Target {
  priority: number | null
}

export interface AccessTemplate {
  id: number | null
  name: string
  stamp: string
  selection: Selection[]
}

type ChangeAction = "create" | "update" | "revoke"

export interface Profile extends Selection {
  id: string
  available: boolean
  action: ChangeAction | "keep"
  allowed: boolean
  provisioned: boolean
  retiring: boolean
  active: boolean
}

export interface Device {
  id: string
  name: string
  allowed: boolean
  revoked: boolean
  lastSeenUtc: string | null
  publishedRevision: number
  appliedRevision: number
  awaitingPublication: boolean
  profiles: Profile[]
}

export interface Owner {
  id: string
  name: string
  templateId: number | null
  stamp: string
  deviceLimit: number
  enabled: boolean
  published: boolean
  title: string
  included: Selection[]
  excluded: Target[]
  effective: Selection[]
  devices: Device[]
}

export interface Directory {
  interfaces: Endpoint[]
  templates: AccessTemplate[]
  owners: Owner[]
}

export type OwnerDraft = Omit<Owner, "id" | "title" | "effective" | "devices"> & { kind: "owner"; ownerId: string }
export type Draft = OwnerDraft
  | { kind: "template"; templateId: number | null; stamp: string; selection: Selection[] }
  | { kind: "device"; ownerId: string; stamp: string; deviceId: string; allowed: boolean }

export interface Change extends Selection {
  ownerId: string
  deviceId: string
  action: ChangeAction
  active: boolean
  queued: boolean
}

export interface Preview {
  confirmation: string
  interfaces: Endpoint[]
  owners: { id: string; name: string; devices: Pick<Device, "id" | "name">[] }[]
  templateName: string
  ownerCount: number
  deviceCount: number
  changes: Change[]
  effective: Selection[]
}

const path = "/personal"

export function useDirectory() {
  return useQuery({
    queryKey: ["personal"],
    queryFn: async ({ signal }) => (await client.get<Directory>(path, { signal })).data,
    refetchOnWindowFocus: true,
    staleTime: 0,
    retry: false,
  })
}

export function previewChange(draft: Draft, signal: AbortSignal) {
  return client.post<Preview>(path + "/preview", draft, { signal })
    .then(({ data }) => data)
}

function useWrite<T>(operation: (value: T) => Promise<unknown>) {
  const cache = useQueryClient()

  return useMutation({
    mutationFn: operation,
    onSettled: async () => {
      await Promise.all(["personal", "clients", "templates", "xray", "configs"]
        .map((key) => cache.invalidateQueries({ queryKey: [key] })))
    },
  })
}

export function useApplyChange() {
  return useWrite(({ draft, confirmation }: { draft: Draft; confirmation: string }) =>
    client.post(path + "/apply", { ...draft, confirmation }, { timeout: 120000 }))
}

export function useRetryProfiles() {
  return useWrite((id: string) => client.post(`${path}/${id}/retry`, null, { timeout: 120000 }))
}

export function useRefreshInterfaces() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: () => client.post(path + "/refresh", null, { timeout: 120000 }),
    onSuccess: () => cache.invalidateQueries({ queryKey: ["personal"] }),
  })
}

export async function copyInvitation(id: string, signal: AbortSignal) {
  const { data } = await client.post<{ url: string }>(`${path}/${id}/invitation`, null, { signal })
  signal.throwIfAborted()
  return copyText(data.url)
}
