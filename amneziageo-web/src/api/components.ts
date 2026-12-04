import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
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

type ComponentCatalog = Record<ComponentRole, InstalledComponent>

const componentKey = ["components"]

export function useComponents(enabled = true) {
  return useQuery({
    queryKey: componentKey,
    queryFn: async ({ signal }) => (await client.get<ComponentCatalog>("/components", { signal })).data,
    refetchInterval: 30000,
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
