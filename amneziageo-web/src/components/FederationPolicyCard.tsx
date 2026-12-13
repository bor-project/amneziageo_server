import { useId, useState } from "react"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { useFederationRoles, peerKey, summaryKey, replicationKey, saveFederationPolicy } from "@/api/federation"
import type { FederationPeer, FederationPolicy, FederationReplicationRole, FederationRole, RoleDirection } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { federationRoles } from "@/components/federationWords"
import { FederationServiceResult, PeerFields, PeerRow } from "@/components/FederationServiceResult"
import { Help, Switch } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { field, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"

type Permission = "receiveEnabled" | "sendCatalog" | "publishToClients" | "own" | "allowRecovery"

function sharesProfiles(role: FederationRole): role is FederationReplicationRole {
  return role === "amnezia" || role === "subscriptions"
}

export function FederationPolicyCard({ peer, policy, canShare, services, busy }: {
  services: RoleDirection[]
  busy: boolean
  peer: FederationPeer
  policy: FederationPolicy
  canShare: boolean
}) {
  const t = useText()
  const id = useId()
  const cache = useQueryClient()
  const [draft, setDraft] = useState<FederationPolicy | null>(null)
  const [confirm, setConfirm] = useState(false)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)

  const installed = useFederationRoles().data ?? []
  const edit = draft ?? policy
  const https = window.location.protocol === "https:"
  const canEditCopies = canShare && https
  const stale = edit.revision !== policy.revision
  const changed = edit.roles.some((one) => {
    const current = policy.roles.find((item) => item.role === one.role)
    return current === undefined || (one.receiveEnabled ?? one.receiveCatalog) !== current.receiveCatalog
      || one.sendCatalog !== current.sendCatalog || one.own !== current.own ||
      one.publishToClients !== current.publishToClients || Boolean(one.allowRecovery) !== Boolean(current.allowRecovery)
  })
  const trustChanges = edit.roles.filter((one) => one.own !== (policy.roles.find((item) => item.role === one.role)?.own ?? false))

  function change(role: FederationRole, permission: Permission, value: boolean) {
    setDraft({
      ...edit,
      roles: edit.roles.map((one) => {
        if (one.role !== role) { return one }
        if (permission === "receiveEnabled" && !value) { return { ...one, receiveEnabled: false, allowRecovery: false } }
        if (permission === "own" && !value) { return { ...one, own: false, allowRecovery: false } }
        if (permission === "sendCatalog" && !value) { return { ...one, sendCatalog: false, publishToClients: false } }
        return { ...one, [permission]: value }
      }),
    })
  }

  function reset() {
    setDraft(null)
    setError(null)
  }

  async function save() {
    if (busy || pending || stale || !changed) { return }
    setConfirm(false)
    setPending(true)
    setError(null)
    try {
      const updated = await saveFederationPolicy(peer.serverId, peer.pairedAt, edit)
      await cache.cancelQueries({ queryKey: peerKey })
      cache.setQueryData<FederationPeer[]>(peerKey, (previous) =>
        previous?.map((one) => one.serverId === updated.serverId ? updated : one))
      for (const { role } of trustChanges) {
        if (sharesProfiles(role)) {
          cache.removeQueries({ queryKey: replicationKey(peer.serverId, role, "full") })
        }
      }
      for (const { role } of updated.roles) {
        if (sharesProfiles(role)) {
          void cache.invalidateQueries({ queryKey: replicationKey(peer.serverId, role) })
        }
      }
      setDraft(null)
      void cache.invalidateQueries({ queryKey: summaryKey })
      void cache.invalidateQueries({ queryKey: ["federation", "recovery", peer.serverId] })
      void cache.invalidateQueries({ queryKey: peerKey })
    } catch (failure) {
      setError(failure)
      void cache.invalidateQueries({ queryKey: peerKey })
    } finally {
      setPending(false)
    }
  }

  const locked = busy || pending || stale
  const restricted = canShare && !https ? t("federation.replicaHttps") : undefined
  return <>
    {services.map((service) => {
      const { role, direction, profiles } = service
      const one = edit.roles.find((item) => item.role === role)
      if (!one) { return null }
      const local = installed.includes(role)
      const copies = sharesProfiles(role) && (profiles ?? role === "subscriptions")
      const configuredIn = direction === "receive" || direction === "both"
      const configuredOut = direction === "send" || direction === "both"
      const receive = configuredIn && (one.receiveEnabled ?? one.receiveCatalog)
      const send = configuredOut && one.sendCatalog
      const title = services.length === 1 ? t("federation.sync") : t(federationRoles[role])
      return <section className="divide-y divide-line" key={role} aria-label={t(federationRoles[role])} aria-busy={pending}>
        <PeerRow title={title} icon="refresh">
          <PeerFields>
            <div className="grid gap-y-3 [&>div]:w-28 [&>div]:justify-between">
              <Switch id={`federation-${role}-receive`} caption={t("federation.receive")} value={receive}
                disabled={locked || !configuredIn || copies && (!canEditCopies || !local && !receive)}
                title={copies ? restricted : undefined}
                onChange={(value) => change(role, "receiveEnabled", value)} />
              <Switch id={`federation-${role}-send`} caption={t("federation.send")} value={send}
                disabled={locked || !configuredOut || !local && !send || one.publishToClients && !canEditCopies}
                title={one.publishToClients ? restricted : undefined}
                onChange={(value) => change(role, "sendCatalog", value)} />
            </div>
            <FederationServiceResult peer={peer} service={service} />
          </PeerFields>
        </PeerRow>
        {local && (copies || configuredOut) && <PeerRow title={t("federation.access")} icon="shield">
          <div className="flex flex-wrap items-end gap-x-6 gap-y-4">
            {copies && <div className="w-full max-w-80">
              <ServerType own={one.own} disabled={locked || !canEditCopies}
                onChange={(value) => change(role, "own", value)} />
            </div>}
            {copies && configuredIn && one.own && <div className="py-2">
              <Switch id={`${id}-${role}-allowRecovery`} caption={t("federation.allowRecovery")}
                value={!!one.allowRecovery && receive} disabled={locked || !canEditCopies || !receive}
                title={restricted} onChange={(value) => change(role, "allowRecovery", value)} />
            </div>}
            {configuredOut && <div className="py-2">
              <Switch id={`${id}-${role}-publish`} caption={t("federation.publishToClients")}
                value={one.publishToClients && send} disabled={locked || !canEditCopies || !send}
                title={restricted} onChange={(value) => change(role, "publishToClients", value)} />
            </div>}
          </div>
        </PeerRow>}
      </section>
    })}
    {(stale || error !== null) && <p role="alert" className="p-4 text-sm text-alarm">
      {t(stale ? "federation.policyChanged" : complaint(error))}
    </p>}
    {(draft !== null || pending) && <div className="flex flex-wrap justify-end gap-2 px-4 py-3">
      <button type="button" className={secondary} disabled={pending} onClick={reset}>{t("apiTokens.cancel")}</button>
      <button type="button" className={`flex items-center gap-2 ${primary}`} disabled={busy || pending || stale || !changed}
        onClick={() => trustChanges.length ? setConfirm(true) : void save()}>
        {pending && <Glyph name="refresh" className="size-4 motion-safe:animate-spin" />}
        {t(pending ? "federation.savingPolicy" : "outbounds.save")}
      </button>
    </div>}
    {confirm && <Dialog title={t("federation.confirmTrust")} onClose={() => setConfirm(false)} actions={<>
      <button type="button" className={secondary} onClick={() => setConfirm(false)}>{t("apiTokens.cancel")}</button>
      <button type="button" className={primary} disabled={stale} onClick={() => void save()}>{t("outbounds.save")}</button>
    </>}>
      <p className="break-all">{peer.address}</p>
      <ul className="mt-2 space-y-2">
        {trustChanges.map((one) => <li key={one.role}>
          <span className="font-medium">{t(federationRoles[one.role])}</span>
          <p>{t(one.own ? "federation.trustAllowsKeys" : "federation.trustRevokesGrants")}</p>
        </li>)}
      </ul>
    </Dialog>}
  </>
}

function ServerType({ own, disabled, onChange }: {
  own: boolean
  disabled: boolean
  onChange: (own: boolean) => void
}) {
  const t = useText()
  const id = useId()
  const [placement, setPlacement] = useState<"above" | "below" | null>(null)
  const hint = id + "-hint"

  function show(button: HTMLButtonElement) {
    setPlacement(button.getBoundingClientRect().top < 200 ? "below" : "above")
  }

  return <div className="min-w-0">
    <div className="relative flex items-center gap-1">
      <label className={label} htmlFor={id}>{t("federation.ownership")}</label>
      <button type="button" className="-my-1 inline-flex size-6 items-center justify-center"
        aria-label={t("federation.ownership")} aria-describedby={hint}
        onPointerEnter={(event) => {
          if (event.pointerType === "mouse") { show(event.currentTarget) }
        }}
        onPointerLeave={(event) => {
          if (event.pointerType === "mouse" && document.activeElement !== event.currentTarget) { setPlacement(null) }
        }}
        onFocus={(event) => show(event.currentTarget)} onBlur={() => setPlacement(null)}
        onClick={(event) => {
          event.currentTarget.focus()
          show(event.currentTarget)
        }}
        onKeyDown={(event) => {
          if (event.key === "Escape") { setPlacement(null) }
        }}>
        <Help />
      </button>
      <span role="tooltip" id={hint} hidden={!placement}
        className={`absolute left-0 z-20 w-full max-w-80 rounded-lg border border-line bg-surface p-3 text-xs text-ink shadow-lg
          ${placement === "below" ? "top-full mt-2" : "bottom-full mb-2"}`}>
        {t(own ? "federation.ownHint" : "federation.trustedHint")}
      </span>
    </div>
    <select id={id} className={`mt-1 ${field}`} disabled={disabled} value={own ? "own" : "trusted"}
      onChange={(event) => onChange(event.target.value === "own")}>
      <option value="trusted">{t("federation.trustedServer")}</option>
      <option value="own">{t("federation.ownServer")}</option>
    </select>
  </div>
}
