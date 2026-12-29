import { useQuery } from "@tanstack/react-query"
import { client } from "./client"
import { usePersonalWrite } from "./personal"
import type { Target } from "./personal"

export interface Source {
  protocol: Target["protocol"]
  id: string
}

export interface Candidate extends Source {
  name: string
  clientId: string
  server: string
  interfaceId: string
  interfaceName: string
  conflict: "shared" | "occupied" | "unavailable" | "external" | "credentials" | null
}

export type Adoption = {
  profiles: Source[]
} & ({ ownerId: string } | { ownerName: string })
  & ({ deviceId: string } | { deviceName: string })

interface Assignment extends Pick<Candidate, "id" | "protocol" | "name" | "server" | "interfaceName"> {
  linkEffect: "replaced" | "none" | "shared"
  access: "active" | "disabled"
  history: "preserved" | "aggregate" | "none"
}

export interface AdoptionPreview {
  confirmation: string
  ownerName: string
  deviceName: string
  profiles: Assignment[]
  restartXray: boolean
  automatic: Pick<Candidate, "protocol" | "server" | "interfaceName">[]
}

const path = "/personal/adoption"

export function useCandidates() {
  return useQuery({
    queryKey: ["personal", "adoption"],
    queryFn: async ({ signal }) => (await client.get<{ candidates: Candidate[] }>(path, { signal })).data.candidates,
    retry: false,
    gcTime: 0,
    refetchOnWindowFocus: false,
  })
}

export function useAdoptionPreview(draft: Adoption) {
  return useQuery({
    queryKey: ["personal-adoption-preview", draft],
    queryFn: async ({ signal }) => (await client.post<AdoptionPreview>(path + "/preview", draft, { signal })).data,
    retry: false,
    gcTime: 0,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  })
}

export function useApplyAdoption() {
  return usePersonalWrite(async ({ draft, confirmation }: { draft: Adoption; confirmation: string }) => {
    const response = await client.post<{ ownerId: string; deviceId: string }>(path + "/apply",
      { ...draft, confirmation }, { timeout: 120000 })
    return response.data
  })
}
