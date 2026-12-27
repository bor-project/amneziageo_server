import { useId, useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { saveXrayReplication, xrayReplicationQuery } from "@/api/federation"
import type { FederationXrayLink } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { ReplicaLink } from "@/components/FederationReplicationCard"
import { xraySubscriptions } from "@/components/xrayLinks"
import type { ReplicaSection } from "@/components/peerDraft"
import { RequestProblem } from "@/components/RequestProblem"
import { card, field, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"

export function FederationXrayReplication({ serverId, role, view, locked }: ReplicaSection & {
  serverId: string
  locked: boolean
}) {
  const t = useText()
  const cache = useQueryClient()
  const heading = useId()
  const [draft, setDraft] = useState<{ ids: string[]; expected: string[]; version: string }>()
  const [filter, setFilter] = useState("")
  const [confirm, setConfirm] = useState(false)
  const [links, setLinks] = useState<FederationXrayLink[]>([])
  const query = useQuery(xrayReplicationQuery(serverId, role, view))
  const saved = query.data
  const mutation = useMutation({
    mutationFn: (state: NonNullable<typeof draft>) =>
      saveXrayReplication(serverId, role, view, state.ids, state.expected, state.version),
    onSuccess: async (result) => {
      setDraft(undefined)
      setLinks(result.links)
      await cache.invalidateQueries({ queryKey: ["federation", "replication", serverId, role] })
    },
    onError: () => { void query.refetch() },
  })

  if (!saved) {
    return query.error ? <p className="text-sm text-alarm" role="alert"><RequestProblem error={query.error} /></p> : null
  }

  if (!saved.choices.length && !draft && !links.length) {
    return null
  }

  const ids = draft?.ids ?? saved.ids
  const title = role === "amnezia" ? "federation.xrayConfigs" : "federation.xraySubscriptions"
  const viewLabel = view === "public" ? "federation.xrayPublic" : "federation.xrayFull"
  const stale = draft && (draft.version !== saved.linkVersion || draft.expected.length !== saved.ids.length
    || draft.expected.some((id) => !saved.ids.includes(id)))
  const disabled = locked || mutation.isPending || !!stale
  const search = filter.trim().toLocaleLowerCase()
  const choices = saved.choices.filter((choice) => !search
    || choice.name.toLocaleLowerCase().includes(search) || choice.interfaceName.toLocaleLowerCase().includes(search))

  function toggle(id: string) {
    if (!saved) { return }
    const updated = ids.includes(id) ? ids.filter((one) => one !== id) : [...ids, id]
    const expected = draft?.expected ?? saved.ids
    const changed = updated.length !== expected.length || updated.some((one) => !expected.includes(one))
    setDraft(changed ? { ids: updated, expected, version: draft?.version ?? saved.linkVersion } : undefined)
    mutation.reset()
  }

  function save() {
    setConfirm(false)
    if (draft && !disabled && ids.length <= (saved?.limit ?? 0)) { mutation.mutate(draft) }
  }

  return <section className={`min-w-0 space-y-3 p-4 ${card}`} aria-labelledby={heading}>
    <h2 id={heading} className="text-sm font-semibold text-ink">{t(title)} · {t(viewLabel)}</h2>
    <fieldset className="min-w-0 space-y-2" disabled={disabled}>
      <legend className="text-xs text-muted">{t("federation.replicaOptions", { count: ids.length, limit: saved.limit })}</legend>
      {saved.choices.length > 8 && <input type="search" aria-label={t("action.search")}
        placeholder={t("action.search")} value={filter} onChange={(event) => setFilter(event.target.value)} className={field} />}
      <ul className="max-h-64 divide-y divide-line overflow-y-auto rounded-lg border border-line">
        {choices.map((choice) => <li key={choice.id}>
          <label className="flex items-center gap-2 px-3 py-2 text-sm text-ink">
            <input type="checkbox" className="size-4 shrink-0 accent-brand" checked={ids.includes(choice.id)}
              disabled={!ids.includes(choice.id) && ids.length >= saved.limit}
              onChange={() => toggle(choice.id)} />
            <span className="min-w-0 break-words">{choice.name}
              {choice.interfaceName && <span className="ml-1 text-xs text-muted">{choice.interfaceName}</span>}
            </span>
          </label>
        </li>)}
      </ul>
    </fieldset>
    {stale && <p className="text-sm text-alarm" role="alert">{t("federation.replicaChanged")}</p>}
    {mutation.error && <p className="text-sm text-alarm" role="alert"><RequestProblem error={mutation.error} /></p>}
    {draft && <div className="flex flex-wrap gap-2">
      <button type="button" className={secondary} disabled={mutation.isPending}
        onClick={() => { setDraft(undefined); mutation.reset() }}>{t("apiTokens.cancel")}</button>
      <button type="button" className={primary} disabled={disabled || ids.length > saved.limit}
        onClick={() => setConfirm(true)}>{t("outbounds.save")}</button>
    </div>}
    {confirm && <Dialog title={t(view === "public" ? "federation.confirmPublicReplicas" : "federation.confirmReplicas")}
      onClose={() => setConfirm(false)} actions={<div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
        <button type="button" className={secondary} onClick={() => setConfirm(false)}>{t("apiTokens.cancel")}</button>
        <button type="button" className={primary} disabled={disabled} onClick={save}>{t("outbounds.save")}</button>
      </div>}>
      <p>{t(title)} · {t(viewLabel)}</p>
    </Dialog>}
    {links.length > 0 && <Dialog title={t("federation.replicaLinksOnce")} onClose={() => setLinks([])} actions={
      <button type="button" className={primary} onClick={() => setLinks([])}>{t("apiTokens.done")}</button>
    }>
      <div className="max-h-[55vh] space-y-3 overflow-y-auto">
        {links.map((link) => {
          const name = saved.choices.find((choice) => choice.id === link.id)?.name ?? link.id
          return <div key={link.id} className="space-y-2">
            <ReplicaLink url={link.url} name={link.xrayUrl ? `${name} · ${t("xrayClient.mixedSubscription")}` : name} />
            {link.xrayUrl && xraySubscriptions(link.xrayUrl).map((format) =>
              <ReplicaLink key={format.format} url={format.url} name={`${name} · ${format.name}`} />)}
          </div>
        })}
      </div>
    </Dialog>}
  </section>
}
