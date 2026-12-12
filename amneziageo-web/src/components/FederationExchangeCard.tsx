import { useMutation, useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { peerKey, refreshFederationPeer } from "@/api/federation"
import type { FederationCatalog, FederationCatalogItem, FederationPeer, FederationRole } from "@/api/federation"
import { federationExchangeStatus, federationRoles } from "@/components/federationWords"
import { Glyph } from "@/components/Glyph"
import { card, label, tool } from "@/components/styles"
import { bytes } from "@/format"
import { useLanguage, useText } from "@/i18n"

export function FederationExchangeCard({ peer }: { peer: FederationPeer }) {
  const t = useText()
  const language = useLanguage()
  const cache = useQueryClient()
  const exchange = peer.exchange
  const allowed = peer.roles.filter(({ role, direction }) =>
    direction !== "send" && (peer.policy?.roles.some((one) => one.role === role && one.receiveCatalog) ?? true))
  const received = exchange?.catalogs.filter((one) => allowed.some((role) => role.role === one.role)) ?? []
  const refresh = useMutation({
    mutationFn: () => refreshFederationPeer(peer.serverId),
    onSuccess: async (updated) => {
      await cache.cancelQueries({ queryKey: peerKey })
      cache.setQueryData<FederationPeer[]>(peerKey, (previous) =>
        previous?.map((one) => one.serverId === updated.serverId ? updated : one))
      void cache.invalidateQueries({ queryKey: peerKey })
    },
  })

  return <section className={`space-y-4 p-4 ${card}`} aria-labelledby="federation-exchange-heading">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 id="federation-exchange-heading" className="text-sm font-semibold text-ink">{t("federation.exchange")}</h2>
      <button type="button" className={tool} disabled={!exchange?.enabled || refresh.isPending}
        onClick={() => refresh.mutate()}>
        <Glyph name="refresh" className={`size-4 ${refresh.isPending ? "motion-safe:animate-spin" : ""}`} />
        {t(refresh.isPending ? "clientUpdates.checking" : "outbounds.probeNow")}
      </button>
    </div>
    <dl className="grid grid-cols-2 gap-3 text-sm sm:grid-cols-3">
      <div className="col-span-2 sm:col-span-1">
        <dt className={label}>{t("apiTokens.state")}</dt>
        <dd role="status" className={`mt-1 ${exchange?.error ? "text-alarm" : exchange?.lastSuccessAt ? "text-good" : "text-muted"}`}>
          {t(federationExchangeStatus(exchange))}
        </dd>
      </div>
      {exchange?.enabled && <>
        <div>
          <dt className={label}>{t("federation.lastAttempt")}</dt>
          <dd className="mt-1 text-ink">
            {exchange.lastAttemptAt ? new Date(exchange.lastAttemptAt).toLocaleString(language) : t("federation.noExchangeDate")}
          </dd>
        </div>
        <div>
          <dt className={label}>{t("federation.lastSuccess")}</dt>
          <dd className="mt-1 text-ink">
            {exchange.lastSuccessAt ? new Date(exchange.lastSuccessAt).toLocaleString(language) : t("federation.noExchangeDate")}
          </dd>
        </div>
      </>}
    </dl>
    {refresh.error && <p role="alert" className="text-sm text-alarm">{t(complaint(refresh.error))}</p>}
    {received.length > 0 && <div>
      <h3 className="mb-1 text-sm font-semibold text-ink">{t("federation.received")}</h3>
      <div className="divide-y divide-line">
        {received.map((catalog) => <Catalog key={catalog.role} catalog={catalog} />)}
      </div>
    </div>}
  </section>
}

function Catalog({ catalog }: { catalog: FederationCatalog }) {
  const t = useText()
  return <section className="py-2">
    <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
      <h4 className="font-medium text-ink">{t(federationRoles[catalog.role])}</h4>
      <span className={catalog.available ? "text-good" : "text-muted"}>
        {t(catalog.available ? "outbounds.reached" : "outbounds.unreachable")}
      </span>
    </div>
    {catalog.available && catalog.items.length > 0 && <ul className="mt-1 divide-y divide-line pl-3">
      {catalog.items.map((item) => <CatalogItem key={item.id} item={item} role={catalog.role} />)}
    </ul>}
    {catalog.available && catalog.items.length === 0 && (catalog.role === "amnezia" || catalog.role === "updates") &&
      <p className="mt-1 text-xs text-muted">{t("federation.noCatalogItems")}</p>}
  </section>
}

function CatalogItem({ item, role }: { item: FederationCatalogItem, role: FederationRole }) {
  const t = useText()
  if (role === "updates") {
    const details = [item.channel, item.platform, item.architecture, item.bytes == null ? null : bytes(t, item.bytes)]
      .filter(Boolean).join(" · ")
    return <li className="flex flex-wrap justify-between gap-x-4 gap-y-1 py-1 text-sm [overflow-wrap:anywhere]">
      <span className="font-medium text-ink">{item.version}</span>
      <span className="text-muted">{details}</span>
    </li>
  }

  const endpoint = catalogEndpoint(item, role)
  return endpoint && <li className="py-1 text-sm text-ink [overflow-wrap:anywhere]">{endpoint}</li>
}

function catalogEndpoint(item: FederationCatalogItem, role: FederationRole) {
  const { address, port } = item
  if (port == null) { return address }
  if (!address) { return role === "subscriptions" ? `HTTPS · ${port}` : null }
  const host = address.includes(":") && !address.includes("://") && !address.startsWith("[") ? `[${address}]` : address
  return [item.transport, `${host}:${port}`].filter(Boolean).join(" · ")
}
