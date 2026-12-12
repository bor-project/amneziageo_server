import { useState } from "react"
import { Link, useNavigate, useParams } from "react-router-dom"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { useFederationRoles, peerKey, removeFederationPeer, useFederationPeers } from "@/api/federation"
import type { FederationPeer } from "@/api/federation"
import { scopes } from "@/api/scopes"
import { useTail } from "@/components/crumbs"
import { Dialog } from "@/components/Dialog"
import { FederationExchangeCard } from "@/components/FederationExchangeCard"
import { FederationPolicyCard } from "@/components/FederationPolicyCard"
import { FederationRecoveryCard } from "@/components/FederationRecoveryCard"
import { FederationReplicationCard } from "@/components/FederationReplicationCard"
import { federationDirections, federationRoles } from "@/components/federationWords"
import { card, danger, footer, label, secondary, toolRisky } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { OpenPanel } from "@/components/ServerEntry"
import { useServerEntry } from "@/components/useServerEntry"

export function FederationPeerPage() {
  const t = useText()
  const language = useLanguage()
  const canShare = holds(useAppSelector((state) => state.auth.user), scopes.manageClients)
  const { back } = useServerEntry()
  const { serverId } = useParams()
  const navigate = useNavigate()
  const cache = useQueryClient()
  const peers = useFederationPeers()
  const installed = useFederationRoles().data ?? []
  const peer = peers.data?.find((item) => item.serverId === serverId)
  const [removeOpen, setRemoveOpen] = useState(false)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)
  useTail([{ label: peer?.address ?? t("federation.title") }])

  async function remove() {
    if (peer === undefined || pending) { return }
    setPending(true)
    setError(null)
    try {
      await removeFederationPeer(peer.serverId)
      await cache.cancelQueries({ queryKey: peerKey })
      cache.setQueryData<FederationPeer[]>(peerKey, (previous) => previous?.filter((item) => item.serverId !== peer.serverId))
      void cache.invalidateQueries({ queryKey: peerKey })
      navigate(back)
    } catch (failure) {
      setError(failure)
    } finally {
      setPending(false)
    }
  }

  if (peer === undefined) {
    return <div className="mt-4 space-y-4">
      <div role="status" className="text-sm text-muted">
        {t(peers.isPending ? "apiTokens.loading" : peers.error ? complaint(peers.error) : "federation.peerMissing")}
      </div>
      <Link to={back} className={secondary}>{t("action.backToList")}</Link>
    </div>
  }

  return <div className="mt-4 flex max-w-3xl flex-col gap-4">
    <div className={`space-y-4 p-4 ${card}`}>
      <dl className="grid gap-3 text-sm sm:grid-cols-2">
        <div className="sm:col-span-2">
          <dt className={label}>{t("federation.remoteAddress")}</dt>
          <dd className="mt-1 flex flex-wrap items-center justify-between gap-2 break-all text-ink">
            {peer.address} <OpenPanel address={peer.address} />
          </dd>
        </div>
        <div>
          <dt className={label}>{t("apiTokens.state")}</dt>
          <dd className="mt-1 text-good">{t("federation.paired")}</dd>
        </div>
        <div>
          <dt className={label}>{t("federation.pairedAt")}</dt>
          <dd className="mt-1 text-ink">{new Date(peer.pairedAt).toLocaleString(language)}</dd>
        </div>
      </dl>
      {(!peer.exchange?.enabled || !peer.policy) && <section>
        <h2 className="mb-1 text-sm font-semibold text-ink">{t("federation.roles")}</h2>
        <ul className="divide-y divide-line">
          {peer.roles.map((one) => <li className="flex flex-wrap justify-between gap-2 py-2 text-sm" key={one.role}>
            <span className="font-medium text-ink">{t(federationRoles[one.role])}</span>
            <span className="text-muted">{t(federationDirections[one.direction])}</span>
          </li>)}
        </ul>
      </section>}
    </div>
    {peer.exchange?.enabled && peer.policy && <FederationPolicyCard key={peer.serverId + peer.pairedAt + ":policy"}
      peer={peer} policy={peer.policy} canShare={canShare} />}
    {canShare && window.location.protocol === "https:" && peer.exchange?.enabled &&
      peer.policy?.roles.some((one) => installed.includes(one.role) && one.own && one.allowRecovery) &&
      <FederationRecoveryCard key={peer.serverId + peer.pairedAt + ":recovery"} serverId={peer.serverId} />}
    <FederationExchangeCard key={peer.serverId + peer.pairedAt + ":exchange"} peer={peer} />
    {canShare && peer.exchange?.enabled && peer.roles.flatMap(({ role, direction, profiles }) => {
      if (!installed.includes(role) || !(profiles ?? role === "subscriptions")
        || !peer.policy?.roles.some((item) => item.role === role && item.sendCatalog)) { return [] }
      if ((role !== "subscriptions" && role !== "amnezia") || (direction !== "send" && direction !== "both")) { return [] }
      const key = peer.serverId + peer.pairedAt + role
      const own = peer.policy?.roles.some((one) => one.role === role && one.own)
      return [
        <FederationReplicationCard key={key + "public"} serverId={peer.serverId} address={peer.address} role={role} view="public" />,
        ...(own ? [
          <FederationReplicationCard key={key + "full"} serverId={peer.serverId} address={peer.address} role={role} view="full" />,
        ] : []),
      ]
    })}
    <div className={`max-sm:static ${footer}`}>
      <button type="button" className={`mr-auto ${toolRisky}`}
        onClick={() => {
          setError(null)
          setRemoveOpen(true)
        }}>{t("federation.remove")}</button>
      <Link to={back} className={secondary}>{t("action.close")}</Link>
    </div>
    {removeOpen && <Dialog title={t("federation.confirmRemove")} onClose={() => {
      if (!pending) { setRemoveOpen(false) }
    }} actions={<>
      <button type="button" className={secondary} disabled={pending} onClick={() => setRemoveOpen(false)}>
        {t("apiTokens.cancel")}
      </button>
      <button type="button" className={danger} disabled={pending} onClick={() => void remove()}>
        {t(pending ? "federation.removing" : "outbounds.remove")}
      </button>
    </>}>
      <p className="break-all">{peer.address}</p>
      {error !== null && <p role="alert" className="mt-2 text-alarm">{t(complaint(error))}</p>}
    </Dialog>}
  </div>
}
