import { useState } from "react"
import type { FederationPeer } from "@/api/federation"
import { usePersonalGrants } from "@/api/personalGrants"
import type { PersonalGrants } from "@/api/personalGrants"
import { Dialog } from "@/components/Dialog"
import { EndpointLabel, Protocol } from "@/components/PersonalParts"
import { grantPlan } from "@/components/personal"
import { RequestProblem } from "@/components/RequestProblem"
import { card, danger, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

export function FederationPersonalGrants({ peer, locked }: { peer: FederationPeer; locked: boolean }) {
  const t = useText()
  const { query, save } = usePersonalGrants(peer.serverId, peer.pairedAt)
  const [original, edit] = useState<PersonalGrants | null>(null)
  const saved = query.data
  if (!saved && !query.error) return null

  const options = saved && grantPlan(saved, new Set())
  const stale = original && !save.isPending && (original.revision !== saved?.revision || original.canGrant !== saved?.canGrant)
  const canEdit = options?.rows.some((row) => row.allowed)

  return <section className={`space-y-2 p-4 text-sm ${card}`}>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="font-semibold text-ink">{t("federation.personal")}</h2>
      <div className="flex flex-wrap gap-2">
        <button type="button" className={tool} disabled={locked || query.isFetching || save.isPending}
          onClick={() => void query.refetch()}>{t(query.isFetching ? "templates.refreshing" : "xrayClient.refresh")}</button>
        {saved && canEdit && <button type="button" className={tool} disabled={locked || query.isFetching || !!query.error || save.isPending}
          onClick={() => { save.reset(); edit(saved) }}>{t("personal.change")}</button>}
      </div>
    </div>
    {saved && options && <div role="status" className="flex flex-wrap gap-x-4 gap-y-1 text-muted">
      {options.rows.length ? t("personal.selected", { count: saved.selected.length, total: options.rows.length })
        : t("personal.emptyInterfaces")}
      {saved.pendingRevocations > 0 &&
        <span className="text-warn">{t("federation.personalPending", { count: saved.pendingRevocations })}</span>}
    </div>}
    {query.error && <div role="alert" className="text-alarm"><RequestProblem error={query.error} /></div>}
    {original && <GrantDialog original={original} address={peer.address} save={save} close={() => edit(null)}
      locked={locked || query.isFetching || !!query.error} stale={!!stale} />}
  </section>
}

function GrantDialog({ original, address, save, close, locked, stale }: {
  original: PersonalGrants
  address: string
  save: ReturnType<typeof usePersonalGrants>["save"]
  close: () => void
  locked: boolean
  stale: boolean
}) {
  const t = useText()
  const [toggled, setToggled] = useState(new Set<string>())
  const [review, setReview] = useState(false)
  const plan = grantPlan(original, toggled)
  const changed = plan.added.length + plan.removed.length > 0
  const disabled = locked || stale || save.isPending
  const cancel = () => { if (!save.isPending) close() }

  function toggle(key: string) {
    const next = new Set(toggled)
    if (!next.delete(key)) next.add(key)
    setToggled(next)
  }

  function next() {
    if (disabled || !changed) return
    if (!review) setReview(true)
    else save.mutate(plan.change, { onSuccess: close })
  }

  return <Dialog wide title={t(review ? "personal.review" : "federation.personalGrant")} onClose={cancel} actions={
    <div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} disabled={save.isPending} onClick={cancel}>{t("action.cancel")}</button>
      <button type="button" className={review && plan.removed.length ? danger : primary}
        disabled={disabled || !changed} onClick={next}>
        {t(save.isPending ? "clients.busy" : review ? "personal.apply" : "personal.review")}
      </button>
    </div>
  }>
    <div className="space-y-3">
      <div className="font-medium wrap-anywhere">{address}</div>
      {stale ? <div role="alert" className="text-alarm">{t("personal.changed")}</div> :
        save.error && <div role="alert" className="text-alarm"><RequestProblem error={save.error} /></div>}
      {review ? <>
        <GrantChanges rows={plan.added} />
        <GrantChanges rows={plan.removed} revoke />
      </> : <fieldset disabled={disabled} className={`min-w-0 divide-y divide-line ${card}`}>
        {plan.rows.map(({ item, key, checked, allowed }) =>
          <label key={key} className="flex flex-wrap items-center gap-2 px-4 py-3">
            <span className="flex min-w-0 grow basis-36 items-center gap-3">
              <input type="checkbox" className="size-4 shrink-0 accent-brand"
                disabled={!allowed} checked={checked} onChange={() => toggle(key)} />
              <EndpointLabel item={item} withServer={false} />
            </span>
            <Protocol protocol={item.protocol} />
            {!item.available && <span className="text-xs text-warn">{t("personal.notAvailable")}</span>}
          </label>)}
      </fieldset>}
    </div>
  </Dialog>
}

function GrantChanges({ rows, revoke }: { rows: ReturnType<typeof grantPlan>["rows"]; revoke?: boolean }) {
  const t = useText()
  if (!rows.length) return null
  return <div className="space-y-2">
    <h3 className={revoke ? "font-semibold text-alarm" : "font-semibold text-ink"}>
      {t(revoke ? "federation.personalRevoke" : "federation.personalGrant")}
    </h3>
    <ul className={`divide-y divide-line ${card}`}>
      {rows.map(({ key, item }) => <li key={key} className="flex flex-wrap items-center gap-2 px-4 py-3">
        <EndpointLabel item={item} withServer={false} />
        <Protocol protocol={item.protocol} />
      </li>)}
    </ul>
  </div>
}
