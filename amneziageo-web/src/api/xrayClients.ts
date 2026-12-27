import { client } from "./client"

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
  trafficLimit: number
  ipLimit: number
  group: string
}

export interface XrayAccountDetails extends XrayAccount {
  subscriptionId: string
  subscription: string
  mixedSubscription: string
  status: "active" | "disabled" | "expired" | "spent" | "detached" | "pending" | "missing" | "unavailable"
  problem: string | null
  policy: XrayPolicy | null
  traffic: { upload: number; download: number } | null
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
  return (await client.get<XrayAccountDetails>(accounts + "/" + id, { ...options, signal })).data
}

export async function listXrayImportCandidates(id: string, signal: AbortSignal) {
  return (await client.get<string[]>(accounts + "/candidate/" + id, { ...options, signal })).data
}

export async function importXrayAccount(interfaceId: string, email: string) {
  return (await client.post<{ id: string }>(accounts + "/import", { interfaceId, email }, options)).data
}

export async function issueXrayConfiguration(interfaceId: string, draft: ConfigurationDraft) {
  return (await client.post<{ ready: boolean }>(inbounds + "/" + interfaceId + "/configurations", draft, options)).data
}

export async function revokeXrayConfiguration(id: string) {
  await client.delete(inbounds + "/configurations/" + id, options)
}

export async function saveXrayPolicy(id: string, policy: XrayPolicy) {
  await client.put(accounts + "/" + id + "/policy", policy, options)
}

export async function saveXraySubscription(id: string, subscriptionId: string) {
  await client.put(accounts + "/" + id + "/subscription", { subscriptionId }, options)
}
