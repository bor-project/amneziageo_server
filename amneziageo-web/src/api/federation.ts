import { useQuery } from "@tanstack/react-query"
import { client } from "./client"

export type FederationRole = "amnezia" | "updates" | "subscriptions"
export type FederationDirection = "send" | "receive" | "both"

export interface RoleDirection {
  role: FederationRole
  direction: FederationDirection
}

export interface FederationPeer {
  serverId: string
  address: string
  roles: RoleDirection[]
  pairedAt: string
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

export async function removeFederationPeer(serverId: string) {
  await client.delete(`/federation/peers/${encodeURIComponent(serverId)}`)
}
