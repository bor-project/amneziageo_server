import type { SubscriptionViews } from "./subscription"
import { client } from "./client"
import { readXrayJson, stringifyXrayJson } from "./xrayJson"

export interface XrayAccount {
  id: string
  name: string
}

export interface XrayConfiguration {
  id: string
  clientId: string
  interfaceId: string
  interfaceName: string
  name: string
  subscriptionId: string
  ready: boolean
  links: string[]
}

export interface XrayPolicy {
  enabled: boolean
  expiryTime: number
  trafficLimit: number | bigint
  ipLimit: number
  limitHwid: number | null
  hostIds: string[] | null
  group: string
}

export interface XrayAccountDetails extends XrayAccount {
  subscriptionId: string
  subscriptionViews?: SubscriptionViews
  subscription: string
  mixedSubscription: string
  status: "active" | "disabled" | "expired" | "spent" | "ip-limited" | "detached" | "pending" | "missing" | "unavailable"
  problem: string | null
  policy: XrayPolicy | null
  policyRevision: string | null
  availableHosts: { id: string; name: string }[]
  traffic: { upload: number | bigint; download: number | bigint; blockedUntil?: number | null } | null
  configurations: XrayConfiguration[]
}

interface ConfigurationDraft {
  id: string
  name?: string
  subscriptionId?: string
  clientId?: string
}

const accounts = "/clients/xray"
const inbounds = "/interfaces/xray"
const options = { timeout: 60000 }

export async function listXrayAccounts(signal: AbortSignal) {
  return (await client.get<XrayAccount[]>(accounts, { signal })).data
}

export async function readXrayAccount(id: string, signal: AbortSignal) {
  return (await client.get<XrayAccountDetails>(accounts + "/" + id, { ...options, signal, transformResponse: readXrayJson })).data
}

export async function issueXrayConfiguration(interfaceId: string, draft: ConfigurationDraft) {
  return (await client.post<{ ready: boolean }>(inbounds + "/" + interfaceId + "/configurations", draft, options)).data
}

export async function revokeXrayConfiguration(id: string) {
  await client.delete(inbounds + "/configurations/" + id, options)
}

export async function saveXrayPolicy(id: string, policy: XrayPolicy, revision: string | null) {
  await client.put(accounts + "/" + id + "/policy", stringifyXrayJson(policy), {
    ...options,
    headers: { "Content-Type": "application/json", "If-Match": revision ? `"${revision}"` : undefined },
  })
}

export async function saveXraySubscription(id: string, subscriptionId: string) {
  await client.put(accounts + "/" + id + "/subscription", { subscriptionId }, options)
}
