import type { ProxyDestination, ProxyTargetGrant } from "@/api/proxies"

export function proxyTargetAddress({ host, port }: ProxyDestination) {
  const name = host.startsWith("[") && host.endsWith("]") ? host.slice(1, -1) : host
  return name.includes(":") ? "[" + name + "]:" + port : name + ":" + port
}

export interface GrantedTarget extends ProxyDestination {
  sources: Map<string, string>
}

export function proxyTargetKey(target: ProxyDestination) {
  return proxyTargetAddress({ host: target.host.trim().toLowerCase(), port: target.port })
}

export function groupProxyTargetGrants(grants: ProxyTargetGrant[]) {
  const targets = new Map<string, GrantedTarget>()
  for (const grant of grants) {
    const key = proxyTargetKey(grant)
    let target = targets.get(key)
    if (target === undefined) {
      target = { host: grant.host, port: grant.port, sources: new Map() }
      targets.set(key, target)
    }
    target.sources.set(grant.serverId, grant.address || grant.serverId)
  }
  return targets
}
