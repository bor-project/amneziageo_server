import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import type { FederationRole } from "./federation"
import { client } from "./client"

export type ComponentRole = "updates" | "subscriptions" | "configs"
export type ComponentState = "running" | "stopped" | "not installed" | "unknown"
export type ComponentAction = "start" | "stop"

export interface InstalledComponent {
  installed: boolean
  kind: "package" | "docker" | "local" | "none"
  state: ComponentState
  autostart: boolean
}

type ComponentCatalog = Record<ComponentRole, InstalledComponent> & Partial<Record<"proxy" | "amnezia", InstalledComponent>>

const componentKey = ["components"]

export function useComponents(enabled = true) {
  return useQuery({
    queryKey: componentKey,
    queryFn: async ({ signal }) => (await client.get<ComponentCatalog>("/components", { signal })).data,
    enabled,
  })
}

export function useChangeComponent(role: ComponentRole) {
  const cache = useQueryClient()

  return useMutation({
    mutationFn: async (action: ComponentAction) =>
      (await client.post<InstalledComponent>(`/components/${role}/${action}`, null, { timeout: 130000 })).data,
    onMutate: () => cache.cancelQueries({ queryKey: componentKey }),
    onSuccess: (saved) => {
      cache.setQueryData<ComponentCatalog>(componentKey, (previous) =>
        previous === undefined ? previous : { ...previous, [role]: saved })
    },
    onSettled: () => cache.invalidateQueries({ queryKey: componentKey }),
  })
}

export function useInstallComponent() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async ({ role, installed }: { role: FederationRole; installed: boolean }) =>
      (await client.put<InstalledComponent>(`/components/${role}/installation`, { installed }, { timeout: 130000 })).data,
    onMutate: () => cache.cancelQueries({ queryKey: componentKey }),
    onSuccess: (saved, { role }) => {
      cache.setQueryData<ComponentCatalog>(componentKey, (previous) =>
        previous === undefined ? previous : { ...previous, [role]: saved })
    },
    onSettled: async () => {
      await Promise.all([componentKey, ["federation"], ["panel"], ["overview"], ["services"], ["awg"],
        ["subscription"], ["client-updates"], ["outbounds"], ["configs"], ["proxies"], ["clients"]]
        .map((queryKey) => cache.invalidateQueries({ queryKey })))
    },
  })
}
