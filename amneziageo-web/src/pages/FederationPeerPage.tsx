import { useState } from "react"
import { Link, useNavigate, useParams } from "react-router-dom"
import { useMutation, useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import {
  checkFederationPeer, enableFederationPeer, peerKey, removeFederationPeer, summaryKey, useFederationPeers, useFederationRoles,
} from "@/api/federation"
import type { FederationPeer } from "@/api/federation"
import { scopes } from "@/api/scopes"
import { useTail } from "@/components/crumbs"
import { Dialog } from "@/components/Dialog"
import { FederationExchangeCard } from "@/components/FederationExchangeCard"
import { FederationPolicyCard } from "@/components/FederationPolicyCard"
import { FederationRecoveryCard } from "@/components/FederationRecoveryCard"
import { FederationReplicationCard } from "@/components/FederationReplicationCard"
import { federationDirections, federationLinkState, federationRoles } from "@/components/federationWords"
import { Switch } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { card, danger, footer, label, secondary, tool, toolRisky } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { LinkStatus, OpenPanel } from "@/components/ServerEntry"
import { useServerEntry } from "@/components/useServerEntry"

export function FederationPeerPage() {
  const t = useText()
  const { back } = useServerEntry()
  const { serverId } = useParams()
  const peers = useFederationPeers()
  const peer = peers.data?.find((item) => item.serverId === serverId)
  useTail([{ label: peer?.address ?? t("federation.title") }])

  if (peer === undefined) {
    return <div className="mt-4 space-y-4">
      <div role="status" className="text-sm text-muted">
        {t(peers.isPending ? "apiTokens.loading" : peers.error ? complaint(peers.error) : "federation.peerMissing")}
      </div>
      <Link to={back} className={secondary}>{t("action.backToList")}</Link>
    </div>
  }

  return <PeerDetails key={peer.serverId + peer.pairedAt} peer={peer} back={back} />
}

function PeerDetails({ peer, back }: { peer: FederationPeer, back: string }) {
  const t = useText()
  const language = useLanguage()
  const canShare = holds(useAppSelector((state) => state.auth.user), scopes.manageClients)
  const navigate = useNavigate()
  const cache = useQueryClient()
  const installed = useFederationRoles().data ?? []
  const [removeOpen, setRemoveOpen] = useState(false)
  const { serverId, pairedAt, link } = peer
  const state = federationLinkState(peer)
  const change = useMutation({
    mutationFn: async (action: boolean | "remove" | "check") => {
      if (action === "remove") {
        await removeFederationPeer(serverId, pairedAt)
        return null
      }
      return action === "check" ? checkFederationPeer(serverId) : enableFederationPeer(serverId, pairedAt, action)
    },
    onSuccess: async (updated) => {
      await cache.cancelQueries({ queryKey: peerKey })
      cache.setQueryData<FederationPeer[]>(peerKey, (previous) =>
        previous?.flatMap((item) => item.serverId === serverId && item.pairedAt === pairedAt ? updated ?? [] : item))
      if (updated === null) {
        cache.removeQueries({ queryKey: ["federation", "replication", serverId] })
        cache.removeQueries({ queryKey: ["federation", "recovery", serverId] })
        navigate(back, { replace: true })
      }
    },
    onSettled: () => {
      void cache.invalidateQueries({ queryKey: peerKey })
      void cache.invalidateQueries({ queryKey: summaryKey })
    },
  })
  const pending = change.isPending
  const checking = pending && change.variables === "check"
  const mayExchange = state.allowed && peer.exchange?.enabled

  return <div className="mt-4 flex max-w-3xl flex-col gap-4">
    <div className={`space-y-4 p-4 ${card}`}>
      {state.canEnable && link && <div className="flex flex-wrap items-center justify-between gap-3" aria-busy={pending}>
        <Switch id="federation-link-enabled" caption={t("federation.linkEnabled")} value={link.enabled}
          disabled={pending} onChange={(value) => change.mutate(value)} />
        {state.canCheck && <button type="button" className={tool} disabled={pending} onClick={() => change.mutate("check")}>
          <Glyph name="refresh" className={`size-4 ${checking ? "motion-safe:animate-spin" : ""}`} />
          {t(checking ? "clientUpdates.checking" : "federation.checkLink")}
        </button>}
      </div>}
      {!removeOpen && change.error && <p role="alert" className="text-sm text-alarm">{t(complaint(change.error))}</p>}
      <dl className="grid gap-3 text-sm sm:grid-cols-3">
        <div className="sm:col-span-3">
          <dt className={label}>{t("federation.remoteAddress")}</dt>
          <dd className="mt-1 flex flex-wrap items-center justify-between gap-2 break-all text-ink">
            {peer.address} <OpenPanel address={peer.address} />
          </dd>
        </div>
        <div>
          <dt className={label}>{t("apiTokens.state")}</dt>
          <dd className="mt-1" role="status"><LinkStatus peer={peer} /></dd>
        </div>
        {link && <div>
          <dt className={label}>{t("federation.lastCheck")}</dt>
          <dd className="mt-1 text-ink">
            {link.checkedAt ? new Date(link.checkedAt).toLocaleString(language) : t("federation.noExchangeDate")}
          </dd>
        </div>}
        <div>
          <dt className={label}>{t("federation.pairedAt")}</dt>
          <dd className="mt-1 text-ink">{new Date(peer.pairedAt).toLocaleString(language)}</dd>
        </div>
      </dl>
      {(!mayExchange || !peer.policy) && <section>
        <h2 className="mb-1 text-sm font-semibold text-ink">{t("federation.roles")}</h2>
        <ul className="divide-y divide-line">
          {peer.roles.map((one) => <li className="flex flex-wrap justify-between gap-2 py-2 text-sm" key={one.role}>
            <span className="font-medium text-ink">{t(federationRoles[one.role])}</span>
            <span className="text-muted">{t(federationDirections[one.direction])}</span>
          </li>)}
        </ul>
      </section>}
    </div>
    {mayExchange && peer.policy && <FederationPolicyCard
      peer={peer} policy={peer.policy} canShare={canShare} />}
    {canShare && window.location.protocol === "https:" && mayExchange &&
      peer.policy?.roles.some((one) => installed.includes(one.role) && one.own && one.allowRecovery) &&
      <FederationRecoveryCard serverId={serverId} />}
    {state.allowed && <FederationExchangeCard peer={peer} />}
    {canShare && mayExchange && peer.roles.flatMap(({ role, direction, profiles }) => {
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
      <button type="button" className={`mr-auto ${toolRisky}`} disabled={pending}
        onClick={() => {
          change.reset()
          setRemoveOpen(true)
        }}>{t("federation.remove")}</button>
      <Link to={back} className={secondary}>{t("action.close")}</Link>
    </div>
    {removeOpen && <Dialog title={t("federation.confirmRemove")} onClose={() => {
      if (!pending) { change.reset(); setRemoveOpen(false) }
    }} actions={<>
      <button type="button" className={secondary} disabled={pending} onClick={() => { change.reset(); setRemoveOpen(false) }}>
        {t("apiTokens.cancel")}
      </button>
      <button type="button" className={danger} disabled={pending} onClick={() => change.mutate("remove")}>
        {t(pending ? "federation.removing" : "outbounds.remove")}
      </button>
    </>}>
      <p className="break-all">{peer.address}</p>
      {change.error && <p role="alert" className="mt-2 text-alarm">{t(complaint(change.error))}</p>}
    </Dialog>}
  </div>
}
