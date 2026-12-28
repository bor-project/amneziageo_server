import { recheckDns } from "./dns"
import type { RouteLink } from "./routingEntries"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"

export type BalanceStrategy = "priority" | "random" | "best" | "round-robin" | "sticky-client" | "weighted" | "least-load"

export interface BalancerMember {
  name: string
  isKnown: boolean
  isEnabled: boolean
  isAlive: boolean
  mark: number
  connections?: number | null
}

export interface BalancerState {
  isLive: boolean
  preferred?: string | null
  loadAvailable?: boolean
  members: BalancerMember[]
}

export interface Balancer {
  id: number
  name: string
  position: number
  isEnabled: boolean
  strategy: BalanceStrategy
  members: string[]
  weights?: Record<string, number>
  proxyChoices?: Record<string, string>
  dns: string[]
  state: BalancerState
  createdUtc: string
  updatedUtc: string
}

export interface BalancerDraft {
  name: string
  isEnabled: boolean
  strategy: BalanceStrategy
  members: string[]
  weights?: Record<string, number>
  proxyChoices?: Record<string, string>
  dns: string[]
  ruleLinks?: RouteLink[]
}

interface BalanceSettings {
  maxMembers: number
}

const settingsPath = "/balancers/settings"
const settingsKey = ["balancers", "settings"] as const

export function useBalanceSettings(enabled = true) {
  return useQuery({
    queryKey: settingsKey,
    queryFn: async ({ signal }) => (await client.get<BalanceSettings>(settingsPath, { signal })).data,
    enabled,
  })
}

export function useSaveBalanceSettings() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async (maxMembers: number) => (await client.put<BalanceSettings>(settingsPath, { maxMembers })).data,
    onSuccess: async (settings) => {
      await cache.cancelQueries({ queryKey: settingsKey })
      cache.setQueryData(settingsKey, settings)
    },
    onError: () => cache.invalidateQueries({ queryKey: ["balancers"] }),
  })
}

export function useBalancers() {
  return useQuery({
    queryKey: ["balancers"],
    queryFn: async () => (await client.get<Balancer[]>("/balancers")).data,
    refetchInterval: 15000,
  })
}

export function useAddBalancer() {
  return useRefreshing((draft: BalancerDraft) => client.post<Balancer>("/balancers", draft))
}

export function useChangeBalancer() {
  return useRefreshing(({ id, draft }: { id: number; draft: BalancerDraft }) =>
    client.put(`/balancers/${id}`, draft),
  )
}

export function useRemoveBalancer() {
  return useRefreshing(({ id, ruleLinks }: { id: number; ruleLinks: RouteLink[] }) =>
    ruleLinks.length === 0 ? client.delete(`/balancers/${id}`) : client.post(`/balancers/${id}/remove`, { ruleLinks }),
  )
}

export function useMoveBalancer() {
  return useRefreshing(({ id, up, targetId }: { id: number; up: boolean; targetId?: number }) => client.post(`/balancers/${id}/move`, { up, targetId }))
}

export function useSwitchBalancer() {
  return useRefreshing(({ id, on }: { id: number; on: boolean }) =>
    client.post(`/balancers/${id}/switch`, { on }),
  )
}

export function draftOf(balancer: Balancer): BalancerDraft {
  return {
    name: balancer.name,
    isEnabled: balancer.isEnabled,
    strategy: balancer.strategy,
    members: balancer.members,
    weights: balancer.weights ?? {},
    proxyChoices: balancer.proxyChoices ?? {},
    dns: balancer.dns ?? [],
  }
}

export const freshBalancer: BalancerDraft = {
  name: "",
  isEnabled: true,
  strategy: "priority",
  members: [],
  weights: {},
  proxyChoices: {},
  dns: [],
}

function useRefreshing<TArgs, TResult>(call: (args: TArgs) => Promise<TResult>) {
  const queryClient = useQueryClient()

  return useMutation({
    mutationFn: call,
    onError: () => queryClient.invalidateQueries({ queryKey: settingsKey }),
    onSuccess: async () => {
      recheckDns(queryClient)
      await queryClient.invalidateQueries({ queryKey: ["balancers"] })
      await queryClient.invalidateQueries({ queryKey: ["outbounds"] })
      await queryClient.invalidateQueries({ queryKey: ["routing-entries"] })
    },
  })
}
