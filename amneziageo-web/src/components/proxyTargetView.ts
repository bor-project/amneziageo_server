import type { ProxyDestination, ProxyTargetGrant } from "@/api/proxies"
import { normalizeProxyHost } from "./proxyValidation"

export function proxyTargetAddress({ host, port }: ProxyDestination) {
  const name = host.startsWith("[") && host.endsWith("]") ? host.slice(1, -1) : host
  return name.includes(":") ? "[" + name + "]:" + port : name + ":" + port
}

export interface GrantedTarget extends ProxyDestination {
  sources: Map<string, string>
  requireToken?: boolean
}

export function proxyTargetKey(target: ProxyDestination) {
  const host = normalizeProxyHost(target.host) ?? target.host.trim().toLowerCase()
  return proxyTargetAddress({ host, port: target.port })
}

export function groupProxyTargetGrants(grants: ProxyTargetGrant[]) {
  const targets = new Map<string, GrantedTarget>()
  for (const grant of grants) {
    const key = proxyTargetKey(grant)
    let target = targets.get(key)
    if (target === undefined) {
      target = { host: grant.host, port: grant.port, sources: new Map(), requireToken: grant.requireToken ?? undefined }
      targets.set(key, target)
    } else if (target.requireToken === false || grant.requireToken === false) {
      target.requireToken = false
    } else if (grant.requireToken == null) {
      target.requireToken = undefined
    }
    target.sources.set(grant.serverId, grant.address || grant.serverId)
  }
  return targets
}
