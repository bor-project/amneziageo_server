import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"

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
  name: string | null
  adopted: boolean
  available: boolean
  action: ChangeAction | "keep"
  allowed: boolean
  provisioned: boolean
  retiring: boolean
  active: boolean
}

export interface Device {
  id: string
  bound: boolean
  invitable: boolean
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
  routesOnDemand: boolean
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

export type OwnerDraft = Omit<Owner, "id" | "title" | "effective" | "devices"> & {
  kind: "owner"
  ownerId: string
  adoptedPriorities?: Selection[]
}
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

export function usePersonalWrite<T, TResult>(operation: (value: T) => Promise<TResult>) {
  const cache = useQueryClient()

  return useMutation({
    mutationFn: operation,
    onSettled: async () => {
      await Promise.all(["personal", "clients", "client-config", "templates", "xray", "configs"]
        .map((key) => cache.invalidateQueries({ queryKey: [key] })))
    },
  })
}

export function useApplyChange() {
  return usePersonalWrite(({ draft, confirmation }: { draft: Draft; confirmation: string }) =>
    client.post(path + "/apply", { ...draft, confirmation }, { timeout: 120000 }))
}

export function useRetryProfiles() {
  return usePersonalWrite((id: string) => client.post(`${path}/${id}/retry`, null, { timeout: 120000 }))
}

export function useRefreshInterfaces() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: () => client.post(path + "/refresh", null, { timeout: 120000 }),
    onSuccess: () => cache.invalidateQueries({ queryKey: ["personal"] }),
  })
}

type DeviceName = { ownerId: string; stamp: string }
export type NamingTarget =
  | (DeviceName & { kind: "new" })
  | (DeviceName & { kind: "device"; deviceId: string; name: string })
  | (DeviceName & { kind: "profile"; deviceId: string; profileId: string; name: string })
  | { kind: "xray"; id: string; name: string }

function devices(ownerId: string) {
  return `${path}/${encodeURIComponent(ownerId)}/devices`
}

export function useSaveName() {
  return usePersonalWrite(async ({ target, name }: { target: NamingTarget; name: string }) => {
    if (target.kind === "xray") {
      const url = `/interfaces/xray/configurations/${encodeURIComponent(target.id)}/name`
      await client.put(url, { name, previousName: target.name })
      return
    }
    const value = { name, stamp: target.stamp }
    const collection = devices(target.ownerId)
    if (target.kind === "new") {
      await client.post(collection, value)
      return
    }
    const device = collection + "/" + encodeURIComponent(target.deviceId)
    const suffix = target.kind === "profile" ? "/profiles/" + encodeURIComponent(target.profileId) : ""
    await client.put(device + suffix, value)
  })
}

export async function readInvitation(
  ownerId: string,
  deviceId: string,
  target: "mixed" | "awg" | "xray",
  format: "native" | "happ" | "happ-json",
  routing: "add" | "onadd",
  signal: AbortSignal,
) {
  const endpoint = format === "native" ? "invitation" : "happ-invitation"
  const url = `${devices(ownerId)}/${encodeURIComponent(deviceId)}/${endpoint}`
  const params = format === "native" ? { protocol: target === "mixed" ? undefined : target } : { format, routing }
  const { data } = await client.post<{ url: string }>(url, null, { signal, params })
  signal.throwIfAborted()
  return data.url
}
