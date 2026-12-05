import { Link } from "react-router-dom"
import { complaint } from "@/api/auth"
import { useFederationPeers } from "@/api/federation"
import { federationDirections, federationExchangeStatus, federationPeerPath, federationRoles } from "@/components/federationWords"
import { card, chip } from "@/components/styles"
import { useText } from "@/i18n"

export function FederationPeers({ find }: { find: string }) {
  const t = useText()
  const peers = useFederationPeers()
  const shown = peers.data?.filter((peer) => peer.address.toLowerCase().includes(find.trim().toLowerCase())) ?? []

  return <>
    {peers.error && <div role="alert" className="mb-4 text-sm text-alarm">{t(complaint(peers.error))}</div>}
    {shown.length > 0 && <section aria-label={t("federation.title")} className={`mb-4 ${card}`}>
      <h2 className="border-b border-line px-4 py-3 text-sm font-semibold text-ink">{t("federation.title")}</h2>
      <ul className="divide-y divide-line">
        {shown.map((peer) => <li key={peer.serverId} className="flex flex-col gap-2 p-4 sm:flex-row sm:items-start sm:justify-between">
          <div className="min-w-0">
            <Link to={federationPeerPath(peer.serverId)} className="font-semibold text-ink [overflow-wrap:anywhere] hover:text-brand-ink">
              {peer.address}
            </Link>
            <div className={`mt-1 text-xs ${peer.exchange?.error ? "text-alarm" : peer.exchange?.lastSuccessAt ? "text-good" : "text-muted"}`}>
              {t(federationExchangeStatus(peer.exchange))}
            </div>
          </div>
          <div className="flex flex-wrap gap-1">
            {peer.roles.map((one) => <span key={one.role} className={chip} title={t(federationDirections[one.direction])}>
              {t(federationRoles[one.role])}
            </span>)}
          </div>
        </li>)}
      </ul>
    </section>}
  </>
}
