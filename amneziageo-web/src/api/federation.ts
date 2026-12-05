import { useQuery } from "@tanstack/react-query"
import { client } from "./client"

export type FederationRole = "amnezia" | "updates" | "subscriptions"
export type FederationDirection = "send" | "receive" | "both"

export interface RoleDirection {
  role: FederationRole
  direction: FederationDirection
}

export interface FederationCatalogItem {
  id: string
  address?: string | null
  port?: number | null
  version?: string | null
  channel?: string | null
  platform?: string | null
  architecture?: string | null
  bytes?: number | null
}

export interface FederationCatalog {
  role: FederationRole
  available: boolean
  items: FederationCatalogItem[]
}

export interface FederationExchange {
  enabled: boolean
  lastAttemptAt: string | null
  lastSuccessAt: string | null
  error: string | null
  catalogs: FederationCatalog[]
}

export interface FederationPeer {
  serverId: string
  address: string
  roles: RoleDirection[]
  pairedAt: string
  exchange?: FederationExchange
}

export interface InvitationPreview {
  serverId: string
  address: string
  roles: RoleDirection[]
  expiresAt: string
}

interface CreatedInvitation {
  invitation: string
  expiresAt: string
}

export const peerKey = ["federation", "peers"]

export function useFederationPeers() {
  return useQuery({
    queryKey: peerKey,
    queryFn: async ({ signal }) => (await client.get<FederationPeer[]>("/federation/peers", { signal })).data,
    refetchInterval: 15000,
  })
}

export function useFederationRoles() {
  return useQuery({
    queryKey: ["federation", "roles"],
    queryFn: async ({ signal }) => (await client.get<FederationRole[]>("/federation/roles", { signal })).data,
  })
}

export async function createInvitation(address: string, roles: RoleDirection[]) {
  return (await client.post<CreatedInvitation>("/federation/invitations", { address, roles })).data
}

export async function inspectInvitation(invitation: string) {
  return (await client.post<InvitationPreview>("/federation/inspect", { invitation })).data
}

export async function applyInvitation(invitation: string, address: string, roles: RoleDirection[]) {
  return (await client.post<FederationPeer>("/federation/peers", { invitation, address, roles })).data
}

export async function refreshFederationPeer(serverId: string) {
  return (await client.post<FederationPeer>(`/federation/peers/${encodeURIComponent(serverId)}/refresh`)).data
}

export async function removeFederationPeer(serverId: string) {
  await client.delete(`/federation/peers/${encodeURIComponent(serverId)}`)
}

export interface FederationReplicaChoice {
  clientId: number
  name: string
  interfaceName: string
  available: boolean
}

export interface FederationReplication {
  clientIds: number[]
  choices: FederationReplicaChoice[]
  limit: number
  linkVersion: string
}

export interface FederationReplicaLink {
  clientId: number
  url: string
}

interface FederationReplicationSaved {
  clientIds: number[]
  links: FederationReplicaLink[]
}

export function replicationKey(serverId: string) {
  return ["federation", "replication", serverId]
}

export function useFederationReplication(serverId: string) {
  return useQuery({
    queryKey: replicationKey(serverId),
    queryFn: async ({ signal }) =>
      (await client.get<FederationReplication>(replicationPath(serverId), { signal })).data,
  })
}

export async function saveFederationReplication(
  serverId: string, clientIds: number[], expectedClientIds: number[], expectedLinkVersion: string,
) {
  return (await client.put<FederationReplicationSaved>(replicationPath(serverId), { clientIds, expectedClientIds, expectedLinkVersion })).data
}

function replicationPath(serverId: string) {
  return `/federation/peers/${encodeURIComponent(serverId)}/replication`
}
