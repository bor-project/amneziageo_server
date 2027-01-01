import { complaint } from "@/api/auth"
import { useServerList } from "@/api/federation"
import { InlineValidation } from "@/components/FormValidation"
import { AdminDetails } from "@/components/AdminDetails"
import { RequestProblem } from "@/components/RequestProblem"
import { useState } from "react"
import { Link } from "react-router-dom"
import { useComponents, useInstallComponent } from "@/api/components"
import type { FederationRole } from "@/api/federation"
import { useTunnelSummaries } from "@/api/outbounds"
import { scopes } from "@/api/scopes"
import { useIsMutating } from "@tanstack/react-query"
import { ComponentPower } from "@/components/ComponentPower"
import { ComponentStatus } from "@/components/ComponentStatus"
import { Dialog } from "@/components/Dialog"
import { PeerRows } from "@/components/FederationPeers"
import { federationRoles } from "@/components/federationWords"
import { Glyph } from "@/components/Glyph"
import { ChannelState } from "@/components/RouteStates"
import { LinkedServerActions } from "@/components/ServerEntry"
import { useMayPair } from "@/components/useServerEntry"
import { card, danger, secondary } from "@/components/styles"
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
const componentRow = "flex flex-col gap-3 px-4 py-3 @min-[30rem]:flex-row @min-[30rem]:items-center"
const componentActions = "ml-auto grid shrink-0 grid-cols-[3.5rem_5.25rem_2.25rem] grid-rows-[2.25rem] gap-x-3 gap-y-2"
const action = "row-start-1 flex h-9 items-center justify-center rounded-lg border border-line-button hover:bg-active disabled:opacity-50"

export function Servers() {
  const t = useText()
  const user = useAppSelector((state) => state.auth.user)
  const catalog = useComponents()
  const tunnels = useTunnelSummaries()
  const vpnInstalled = catalog.data?.amnezia?.installed === true
  const change = useInstallComponent()
  const switching = useIsMutating({ mutationKey: ["power"] }) > 0
  const [confirm, setConfirm] = useState<FederationRole | null>(null)

  function setInstalled(role: FederationRole, installed: boolean) {
    if (change.isPending) { return }
    change.mutate({ role, installed }, { onSuccess: () => setConfirm(null) })
  }

  return <InlineValidation><div className="mt-4 flex min-w-0 flex-col gap-4">
    <section className={`@container ${card}`}>
      <div className={`border-b border-line ${row}`}>
        <h2 className={title}>{t("servers.local")}</h2>
        <span className="break-all text-sm text-muted">{window.location.host}</span>
      </div>
      {catalog.isPending && <p className="p-4 text-sm text-muted" role="status">{t("apiTokens.loading")}</p>}
      {catalog.error && <p role="alert" className="p-4 text-sm text-alarm"><RequestProblem error={catalog.error} /></p>}
      {catalog.data && <ul className="divide-y divide-line" aria-busy={change.isPending}>
        {roles.map((role) => {
          const info = catalog.data[role]
          if (!info) { return null }
          const kind = info.kind
          const separate = kind === "docker" || kind === "package"
          const may = !separate && !catalog.error && holds(user, [scopes.manageAccess, scopes.manageUpdates, ...permissions[role]])
          const busy = change.isPending && change.variables.role === role
          const label = t(federationRoles[role])
          const installed = busy ? !change.variables.installed : info.installed
          const installLabel = t(busy ? "servers.installing" : "servers.install")
          return <li key={role} className={componentRow}>
            <div className="flex min-w-0 flex-1 items-center gap-3">
              <Glyph name={icons[role]} className="size-5 shrink-0 text-muted" />
              <div className="min-w-0">
                <div className="text-sm font-medium text-ink">{label}</div>
                <div className="mt-0.5 flex flex-wrap gap-x-2 text-xs" aria-live="polite">
                  <ComponentStatus role={role} component={info} />
                  {separate && <span className="text-muted">{t(`components.${kind}`)}</span>}
                </div>
              </div>
            </div>
            <div className={componentActions}>
              {installed && <ComponentPower role={role} component={info} disabled={change.isPending || catalog.isError} inComponentRow />}
              {installed && <Link className={`${link} col-start-2 row-start-1 self-center justify-self-center`}
                to={paths[role]}>{t("action.settings")}</Link>}
              {may && (installed
                ? <button type="button" className={`${action} col-start-3 w-9 text-ink-soft`}
                  aria-label={t("servers.removeComponent", { name: label })} title={t("servers.remove")}
                  disabled={change.isPending || switching} onClick={() => {
                    change.reset()
                    setConfirm(role)
                  }}><Glyph name="trash" className="size-4" /></button>
                : <button type="button" className={`${action} col-span-3 w-max min-w-28 justify-self-end px-3 text-sm font-medium text-ink-soft`}
                  aria-label={`${installLabel} ${label}`} disabled={change.isPending || switching} onClick={() => {
                    change.reset()
                    setInstalled(role, true)
                  }}>{installLabel}</button>)}
            </div>
          </li>
        })}
      </ul>}
      {change.error && !confirm && <p role="alert" className="p-4 text-sm text-alarm"><RequestProblem error={change.error} /></p>}
    </section>
    <LinkedServers mayImport={vpnInstalled && holds(user, scopes.manageRouting)}
      tunnels={tunnels} installed={vpnInstalled} />
    {confirm && <Dialog title={t("servers.confirm")} onClose={() => {
      if (!change.isPending) { setConfirm(null); change.reset() }
    }} actions={<div className="grid w-full auto-rows-fr gap-2 min-[480px]:grid-cols-2">
      <button type="button" className={secondary} disabled={change.isPending}
        onClick={() => { setConfirm(null); change.reset() }}>{t("apiTokens.cancel")}</button>
      <button type="button" className={danger} disabled={change.isPending} onClick={() => setInstalled(confirm, false)}>
        {t(change.isPending ? "servers.removing" : "servers.remove")}
      </button>
    </div>}>
      <p className="font-semibold">{t(federationRoles[confirm])}</p>
      {confirm === "amnezia" && <p className="mt-2">{t("servers.vpnStop")}</p>}
      <p className="mt-2">{t("servers.keep")}</p>
      {change.error && <p role="alert" className="mt-2 text-alarm"><RequestProblem error={change.error} /></p>}
    </Dialog>}
  </div></InlineValidation>
}

type Tunnels = ReturnType<typeof useTunnelSummaries>

export function LinkedServers({ role, mayImport, tunnels, installed = false }: {
  role?: FederationRole
  mayImport?: boolean
  tunnels?: Tunnels
  installed?: boolean
}) {
  const t = useText()
  const mayPair = useMayPair()
  const peers = useServerList(mayPair)
  const offline = peers.error && tunnels?.error &&
    complaint(peers.error) === "error.silent" && complaint(tunnels.error) === "error.silent"
  const peerPath = mayPair ? "/federation/peers" : "/components/peers"
  return <>
    <section className={card}>
      <div className={`border-b border-line ${row}`}>
        <h2 className={title}>{t("routing.linkedServers")}</h2>
        <LinkedServerActions role={role} mayPair={mayPair} mayImport={mayImport} />
      </div>
      {offline ? <div role="alert" className="p-4 text-sm text-alarm">
        {t("error.silent")}
        <AdminDetails text={[t("error.silent"), "GET " + peerPath, "GET /components/tunnels", t("admin.request")].join("\n")} />
      </div> : <PeerRows role={role} manage={mayPair} query={peers} />}
    </section>
    {tunnels && !offline && <TunnelLinks installed={installed} outbounds={tunnels} />}
  </>
}

function TunnelLinks({ installed, outbounds }: { installed: boolean, outbounds: Tunnels }) {
  const t = useText()
  const language = useLanguage()
  const may = useAppSelector((state) => holds(state.auth.user, scopes.manageRouting))
  const links = outbounds.data
  if (outbounds.error) { return <p className="text-sm text-alarm" role="alert"><RequestProblem error={outbounds.error} /></p> }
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
