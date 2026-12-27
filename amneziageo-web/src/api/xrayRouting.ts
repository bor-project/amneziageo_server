import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"

export interface XrayRoutingChoice {
  id: string
  name: string
  value: string
  inboundIds?: string[]
}

interface Choices {
  inbounds: XrayRoutingChoice[]
  clients: XrayRoutingChoice[]
}

export interface XrayRoutingPreview {
  revision: string
  enabled: boolean
  canApply: boolean
  local: boolean
  inbounds: XrayRoutingChoice[]
  issues: { rule: number | null; code: string; detail: string; blocking: boolean }[]
  added: string[]
  removed: string[]
  changed: string[]
}

interface XrayTest {
  target: string
  port: number | null
  protocol: "tcp" | "udp"
  inbound: string
  client: string | null
}

interface XrayTestAnswer {
  inbound: string
  verdict: "block" | "dns" | "host" | "out" | "default" | "held"
  outbound: string
  balancers: string[]
}

const route = "/routing-entries/xray"
const queryKey = ["xray", "routing"] as const
const timeout = 70000

export function useXrayRoutingChoices(enabled = true) {
  return useQuery({
    queryKey: [...queryKey, "choices"],
    queryFn: async ({ signal }) => (await client.get<Choices>(route + "/choices", { signal })).data,
    enabled,
    retry: false,
  })
}

export function useXrayRoutingPreview(enabled: boolean) {
  return useQuery({
    queryKey: [...queryKey, "preview", enabled],
    queryFn: async ({ signal }) => (await client.get<XrayRoutingPreview>(route + "/preview", {
      params: { enabled }, signal, timeout,
    })).data,
    retry: false,
  })
}

export function useApplyXrayRouting() {
  const cache = useQueryClient()
  return useMutation({
    mutationFn: async (request: { revision: string; enabled: boolean }) => {
      await client.post(route + "/apply", request, { timeout })
    },
    onSuccess: async () => { await cache.invalidateQueries({ queryKey }) },
  })
}

export function useXrayRoutingTest() {
  return useMutation({
    mutationFn: async (request: XrayTest) =>
      (await client.post<XrayTestAnswer>(route + "/test", request, { timeout })).data,
  })
}
