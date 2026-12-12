import { useState } from "react"
import { Link } from "react-router-dom"
import { complaint } from "@/api/auth"
import { useComponents, useInstallComponent } from "@/api/components"
import { useFederationPeers, useServerSummaries } from "@/api/federation"
import type { FederationRole, ServerSummary } from "@/api/federation"
import { useTunnelSummaries } from "@/api/outbounds"
import { scopes } from "@/api/scopes"
import { ComponentStatus } from "@/components/ComponentStatus"
import { Dialog } from "@/components/Dialog"
import { federationDirections, federationExchangeStatus, federationRoles } from "@/components/federationWords"
import { Glyph } from "@/components/Glyph"
import { ChannelState } from "@/components/RouteStates"
import { OpenPanel } from "@/components/ServerEntry"
import { useMayPair } from "@/components/useServerEntry"
import { card, chip, danger, primary, secondary } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

const roles = ["amnezia", "proxy", "subscriptions", "updates"] as const
const icons = { amnezia: "shield", proxy: "route", subscriptions: "feed", updates: "download" } as const
const paths = { amnezia: "/interfaces", proxy: "/proxies", subscriptions: "/subscriptions", updates: "/updates" }
const permissions = {
  amnezia: [scopes.manageInterfaces, scopes.manageClients, scopes.manageRouting],
  proxy: [scopes.manageProxies],
  subscriptions: [],
  updates: [scopes.manageClientUpdates],
}
const row = "flex flex-wrap items-center justify-between gap-3 px-4 py-3"
const title = "text-sm font-semibold text-ink"
const link = "text-sm font-medium text-brand-ink hover:underline"
const action = "min-w-28 rounded-lg border border-line-button px-3 py-1.5 text-sm font-medium text-ink-soft hover:bg-active disabled:opacity-50"

export function Servers() {
  const t = useText()
  const user = useAppSelector((state) => state.auth.user)
  const catalog = useComponents()
  const change = useInstallComponent()
  const [confirm, setConfirm] = useState<FederationRole | null>(null)

  function setInstalled(role: FederationRole, installed: boolean) {
    if (change.isPending) { return }
    change.mutate({ role, installed }, { onSuccess: () => setConfirm(null) })
  }

  return <div className="mt-4 flex min-w-0 flex-col gap-4">
    <section className={card}>
      <div className={`border-b border-line ${row}`}>
        <h2 className={title}>{t("servers.local")}</h2>
        <span className="break-all text-sm text-muted">{window.location.host}</span>
      </div>
      {catalog.isPending && <p className="p-4 text-sm text-muted" role="status">{t("apiTokens.loading")}</p>}
      {catalog.error && <p role="alert" className="p-4 text-sm text-alarm">{t(complaint(catalog.error))}</p>}
      {catalog.data && <ul className="divide-y divide-line" aria-busy={change.isPending}>
        {roles.map((role) => {
          const info = catalog.data[role]
          if (!info) { return null }
          const separate = info.kind === "docker" || info.kind === "package"
          const may = !separate && !catalog.error && holds(user, [scopes.manageAccess, scopes.manageUpdates, ...permissions[role]])
          const busy = change.isPending && change.variables.role === role
          const label = t(federationRoles[role])
          const verb = t(info.installed ? busy ? "servers.removing" : "servers.remove" : busy ? "servers.installing" : "servers.install")
          return <li key={role} className={row}>
            <div className="flex min-w-0 flex-1 items-center gap-3">
              <Glyph name={icons[role]} className="size-5 shrink-0 text-muted" />
              <div className="min-w-0">
                <div className="text-sm font-medium text-ink">{label}</div>
                <div className="mt-0.5 flex flex-wrap gap-x-2 text-xs" aria-live="polite">
                  <ComponentStatus state={info.state} />
                  {info.kind !== "none" && <span className="text-muted">{t(`components.${info.kind}`)}</span>}
                </div>
              </div>
            </div>
            <div className="flex flex-wrap items-center justify-end gap-x-4 gap-y-2 max-sm:w-full">
              {info.installed && <Link className={link} to={paths[role]}>{t("action.settings")}</Link>}
              {may && <button type="button" className={action} aria-label={`${verb} ${label}`} disabled={change.isPending}
                onClick={() => {
                  change.reset()
                  if (info.installed) { setConfirm(role) } else { setInstalled(role, true) }
                }}>{verb}</button>}
            </div>
          </li>
        })}
      </ul>}
      {change.error && !confirm && <p role="alert" className="p-4 text-sm text-alarm">{t(complaint(change.error))}</p>}
    </section>
    <LinkedServers />
    <TunnelLinks installed={catalog.data?.amnezia?.installed === true} />
    {confirm && <Dialog title={t("servers.confirm")} onClose={() => {
      if (!change.isPending) { setConfirm(null); change.reset() }
    }} actions={<>
      <button type="button" className={secondary} disabled={change.isPending}
        onClick={() => { setConfirm(null); change.reset() }}>{t("apiTokens.cancel")}</button>
      <button type="button" className={danger} disabled={change.isPending} onClick={() => setInstalled(confirm, false)}>
        {t(change.isPending ? "servers.removing" : "servers.remove")}
      </button>
    </>}>
      <p className="font-semibold">{t(federationRoles[confirm])}</p>
      {confirm === "amnezia" && <p className="mt-2">{t("servers.vpnStop")}</p>}
      <p className="mt-2">{t("servers.keep")}</p>
      {change.error && <p role="alert" className="mt-2 text-alarm">{t(complaint(change.error))}</p>}
    </Dialog>}
  </div>
}

export function LinkedServers({ role }: { role?: FederationRole }) {
  const t = useText()
  const mayPair = useMayPair()
  return <section className={card}>
    <div className={`border-b border-line ${row}`}>
      <h2 className={title}>{t("routing.linkedServers")}</h2>
      {mayPair && <Link to={role ? `/settings/servers/new?role=${role}` : "/settings/servers/new"} className={role ? secondary : primary}>
        {t(role ? "servers.add" : "action.add")}
      </Link>}
    </div>
    {mayPair ? <ManagedPeers role={role} /> : <ReadOnlyPeers role={role} />}
  </section>
}

function ManagedPeers({ role }: { role?: FederationRole }) {
  const peers = useFederationPeers()
  return <PeerRows rows={peers.data} error={peers.error} role={role} manage />
}

function ReadOnlyPeers({ role }: { role?: FederationRole }) {
  const peers = useServerSummaries()
  return <PeerRows rows={peers.data} error={peers.error} role={role} manage={false} />
}

function PeerRows({ rows: all, error, manage, role }: {
  rows?: ServerSummary[]
  error: unknown
  manage: boolean
  role?: FederationRole
}) {
  const t = useText()
  const rows = role ? all?.filter((peer) => peer.roles.some((item) => item.role === role)) : all
  if (error) { return <p role="alert" className="p-4 text-sm text-alarm">{t(complaint(error))}</p> }
  if (!rows?.length) { return <p className="p-4 text-sm text-muted">{t(rows ? "outbounds.empty" : "apiTokens.loading")}</p> }
  return <ul className="divide-y divide-line">
    {rows.map((peer) => <li className={row} key={peer.serverId}>
      <div className="min-w-0 flex-1 basis-52">
        {manage ? <Link className="break-all text-sm font-medium text-ink hover:text-brand-ink"
          to={`/settings/servers/peers/${encodeURIComponent(peer.serverId)}${role ? `?role=${role}` : ""}`}>{peer.address}</Link>
          : <span className="break-all text-sm font-medium text-ink">{peer.address}</span>}
        <p className={`mt-1 text-xs ${peer.exchange?.error ? "text-alarm" : peer.exchange?.lastSuccessAt ? "text-good" : "text-muted"}`}>
          {t(federationExchangeStatus(peer.exchange))}
        </p>
      </div>
      <div className="flex min-w-0 flex-wrap gap-1">
        {peer.roles.filter((one) => !role || role === one.role).map((one) =>
          <span className={chip} key={one.role} title={t(federationDirections[one.direction])}>
          {t(role ? federationDirections[one.direction] : federationRoles[one.role])}
        </span>)}
      </div>
      {manage && <OpenPanel address={peer.address} />}
    </li>)}
  </ul>
}

function TunnelLinks({ installed }: { installed: boolean }) {
  const t = useText()
  const language = useLanguage()
  const may = useAppSelector((state) => holds(state.auth.user, scopes.manageRouting))
  const outbounds = useTunnelSummaries()
  const links = outbounds.data
  if (outbounds.error) { return <p className="text-sm text-alarm" role="alert">{t(complaint(outbounds.error))}</p> }
  if (!links?.length) { return null }
  return <section className={card}>
    <h2 className={`border-b border-line px-4 py-3 ${title}`}>{t("servers.tunnels")}</h2>
    <ul className="divide-y divide-line">
      {links.map((item) => <li key={item.id} className={row}>
        <div className="min-w-0 break-all text-sm text-ink">
          {item.name}
          <div className="mt-1 text-xs"><ChannelState outbound={item} t={t} language={language} /></div>
        </div>
        {installed && may && <Link className={link} to={`/routing/channels/${item.id}/edit`}>{t("action.settings")}</Link>}
      </li>)}
    </ul>
  </section>
}
