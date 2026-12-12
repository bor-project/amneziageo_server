import { useInstalled } from "@/api/components"
import { useLocation } from "react-router-dom"
import type { FederationRole } from "@/api/federation"
import { scopes } from "@/api/scopes"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { useSpot } from "@/store/spots"

const origin: Record<FederationRole, string> = {
  amnezia: "/routing/channels",
  proxy: "/proxies",
  subscriptions: "/subscriptions",
  updates: "/updates",
}

export function useServerEntry() {
  const { pathname, search } = useLocation()
  const value = new URLSearchParams(search).get("role")
  const installed = useInstalled()
  const role = value && Object.hasOwn(origin, value) && installed(value as FederationRole) ? value as FederationRole : undefined
  const settings = pathname.startsWith("/settings/servers/")
  const back = useSpot(role ? origin[role] : settings ? "/settings/servers" : origin.amnezia)
  const base = settings ? "/settings/servers" : "/routing/channels/invitations"
  const alternate = pathname.endsWith("/new") ? "apply" : "new"
  return { role, back, settings, switchTo: `${base}/${alternate}${search}` }
}

export function useMayPair() {
  const user = useAppSelector((state) => state.auth.user)
  return holds(user, [scopes.readState, scopes.manageAccess, scopes.manageRouting])
}
