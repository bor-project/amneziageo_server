import { useProxyGrantSummaries } from "@/api/proxies"
import { groupProxyTargetGrants, proxyTargetAddress, proxyTargetKey } from "@/components/proxyTargetView"
import type { GrantedTarget } from "@/components/proxyTargetView"
import { RequestProblem } from "@/components/RequestProblem"
import { card, secondary } from "@/components/styles"
import { useText } from "@/i18n"

export function ProxyTargetSources({ manual = false, sources }: { manual?: boolean; sources?: Map<string, string> }) {
  const t = useText()
  return <div className="flex flex-wrap gap-x-3 gap-y-1 text-xs text-muted">
    {manual && <span>{t("proxies.targetManual")}</span>}
    {sources && [...sources].map(([serverId, address]) =>
      <span key={serverId} className="break-all">{t("proxies.targetSource", { server: address })}</span>)}
  </div>
}

export function GrantedProxyTargets({ targets, onAddManual }: {
  targets: GrantedTarget[]
  onAddManual?: (target: GrantedTarget) => void
}) {
  const t = useText()
  return <ul className="divide-y divide-line">
    {targets.map((target) => <li key={proxyTargetKey(target)} className="flex flex-wrap items-center justify-between gap-2 py-2">
      <div className="min-w-0 space-y-1">
        <div className="break-all text-sm font-medium text-ink">{proxyTargetAddress(target)}</div>
        <ProxyTargetSources sources={target.sources} />
        {target.requireToken !== undefined && <div className="text-xs text-muted">
          {t(target.requireToken ? "proxies.targetTokenRequired" : "proxies.targetTokenOptional")}
        </div>}
      </div>
      {onAddManual && <button type="button" className={secondary} onClick={() => onAddManual(target)}>
        {t("proxies.targetAddManual")}
      </button>}
    </li>)}
  </ul>
}

export function PackageProxyTargetGrants() {
  const t = useText()
  const query = useProxyGrantSummaries()
  const proxies = (query.data?.packageProxies ?? []).flatMap((proxy) => {
    const targets = groupProxyTargetGrants(proxy.udpTargetGrants ?? [])
    return targets.size > 0 ? [{ id: proxy.id, name: proxy.name, targets: [...targets.values()] }] : []
  })
  if (query.error) {
    return <div className="text-sm text-alarm" role="alert"><RequestProblem error={query.error} /></div>
  }
  if (proxies.length === 0) { return null }
  return <section className={paddedCard}>
    <h2 className="text-sm font-semibold text-ink">{t("proxies.packageTargets")}</h2>
    <div className="space-y-3">
      {proxies.map((proxy) => <div key={proxy.id}>
        <h3 className="break-words text-sm font-semibold text-ink">{proxy.name}</h3>
        <GrantedProxyTargets targets={proxy.targets} />
      </div>)}
    </div>
  </section>
}

const paddedCard = "space-y-3 p-4 " + card
