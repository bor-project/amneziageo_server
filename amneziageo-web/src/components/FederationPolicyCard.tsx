import { useId, useState } from "react"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { useFederationRoles, peerKey, replicationKey, saveFederationPolicy } from "@/api/federation"
import type { FederationPeer, FederationPolicy, FederationReplicationRole, FederationRole, FederationRolePolicy } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { federationDirections, federationRoles } from "@/components/federationWords"
import { Switch } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { card, field, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

type Permission = Exclude<keyof FederationRolePolicy, "role">

function sharesProfiles(role: FederationRole): role is FederationReplicationRole {
  return role === "amnezia" || role === "subscriptions"
}

export function FederationPolicyCard({ peer, policy, canShare }: {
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
  const changed = edit.automaticRefresh !== policy.automaticRefresh ||
    edit.roles.some((one) => {
      const current = policy.roles.find((item) => item.role === one.role)
      return current === undefined || one.sendCatalog !== current.sendCatalog || one.receiveCatalog !== current.receiveCatalog ||
        one.own !== current.own || one.publishToClients !== current.publishToClients || one.receiveReplicas !== current.receiveReplicas || one.serveReplicas !== current.serveReplicas ||
        Boolean(one.allowRecovery) !== Boolean(current.allowRecovery)
    })
  const trustChanges = edit.roles.filter((one) => one.own !== (policy.roles.find((item) => item.role === one.role)?.own ?? false))

  function change(role: FederationRole, permission: Permission, value: boolean) {
    setDraft({
      ...edit,
      roles: edit.roles.map((one) => {
        if (one.role !== role) { return one }
        if (permission === "own" && !value) { return { ...one, own: false, allowRecovery: false } }
        if (permission === "sendCatalog" && !value) { return { ...one, sendCatalog: false, publishToClients: false } }
        if (permission === "receiveReplicas" && !value) {
          return { ...one, receiveReplicas: false, serveReplicas: false, allowRecovery: false }
        }
        if (permission === "serveReplicas" && !value) {
          return { ...one, serveReplicas: false, allowRecovery: false }
        }
        return { ...one, [permission]: value }
      }),
    })
  }

  function reset() {
    setDraft(null)
    setError(null)
  }

  async function save() {
    if (pending || stale || !changed) { return }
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
      void cache.invalidateQueries({ queryKey: peerKey })
    } catch (failure) {
      setError(failure)
      void cache.invalidateQueries({ queryKey: peerKey })
    } finally {
      setPending(false)
    }
  }

  function control(one: FederationRolePolicy, permission: Permission, text: TextKey, disabled = false) {
    const handlesCopies = permission !== "sendCatalog" && permission !== "receiveCatalog"
    return <Switch id={`${id}-${one.role}-${permission}`} caption={t(text)} value={Boolean(one[permission])}
      disabled={disabled || pending || stale || (handlesCopies && !canEditCopies)}
      title={handlesCopies && canShare && !https ? t("federation.replicaHttps") : undefined}
      onChange={(value) => change(one.role, permission, value)} />
  }

  return <section className={`space-y-4 p-4 ${card}`} aria-labelledby={id} aria-busy={pending}>
    <h2 id={id} className="text-sm font-semibold text-ink">{t("federation.policy")}</h2>
    <div>
      <label htmlFor={`${id}-mode`} className={label}>{t("federation.refreshMode")}</label>
      <select id={`${id}-mode`} className={`mt-1 sm:w-50 ${field}`} value={edit.automaticRefresh ? "auto" : "manual"}
        disabled={pending || stale} onChange={(event) => setDraft({ ...edit, automaticRefresh: event.target.value === "auto" })}>
        <option value="auto">{t("federation.refreshAutomatically")}</option>
        <option value="manual">{t("federation.refreshManually")}</option>
      </select>
    </div>
    <div className="divide-y divide-line border-t border-line">
      {peer.roles.map(({ role, direction, profiles }) => {
        const one = edit.roles.find((item) => item.role === role)
        const send = direction !== "receive"
        const receive = direction !== "send"
        if (one === undefined || !installed.includes(role)) { return null }
        const copies = sharesProfiles(role) && (profiles ?? role === "subscriptions")

        return <section className="space-y-2 py-3 last:pb-0" key={role} aria-label={t(federationRoles[role])}>
          <div className="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1 text-sm">
            <h3 className="font-medium text-ink">{t(federationRoles[role])}</h3>
            <span className="text-muted">{t(federationDirections[direction])}</span>
          </div>
          <div className="grid gap-3 sm:grid-cols-2">
            {send && control(one, "sendCatalog", "federation.sendCatalog")}
            {receive && control(one, "receiveCatalog", "federation.receiveCatalog")}
            {send && control(one, "publishToClients", "federation.publishToClients", !one.sendCatalog)}
            {copies && <label className="flex flex-wrap items-center gap-2 text-sm text-ink">
              {t("federation.ownership")}
              <select className={field} disabled={pending || stale || !canEditCopies} value={one.own ? "own" : "trusted"}
                onChange={(event) => change(role, "own", event.target.value === "own")}>
                <option value="trusted">{t("federation.trustedServer")}</option>
                <option value="own">{t("federation.ownServer")}</option>
              </select>
            </label>}
            {receive && copies && <>
              {control(one, "receiveReplicas", "federation.receiveReplicas")}
              {control(one, "serveReplicas", "federation.serveReplicas", !one.receiveReplicas)}
              {one.own && control(one, "allowRecovery", "federation.allowRecovery", !one.receiveReplicas || !one.serveReplicas)}
            </>}
          </div>
        </section>
      })}
    </div>
    {(stale || error !== null) && <p role="alert" className="text-sm text-alarm">
      {t(stale ? "federation.policyChanged" : complaint(error))}
    </p>}
    {(draft !== null || pending) && <div className="flex flex-wrap justify-end gap-2">
      <button type="button" className={secondary} disabled={pending} onClick={reset}>{t("apiTokens.cancel")}</button>
      <button type="button" className={`flex items-center gap-2 ${primary}`} disabled={pending || stale || !changed}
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
  </section>
}
