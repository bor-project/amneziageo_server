import { useId, useRef, useState } from "react"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { replicationKey, saveFederationReplication, useFederationReplication } from "@/api/federation"
import type { FederationReplicaLink, FederationReplication } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { Switch } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { card, field, label, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

interface ReplicationDraft {
  trusted: boolean
  clientIds: number[]
  expectedClientIds: number[]
  expectedLinkVersion: string
}

export function FederationReplicationCard({ serverId, address }: { serverId: string; address: string }) {
  const t = useText()
  const heading = useId()
  const query = useFederationReplication(serverId)
  const cache = useQueryClient()
  const [draft, setDraft] = useState<ReplicationDraft | null>(null)
  const [filter, setFilter] = useState("")
  const [confirm, setConfirm] = useState(false)
  const [created, setCreated] = useState<FederationReplicaLink[]>([])
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)

  const current = query.data
  const saved = current?.clientIds ?? []
  const edit = draft ?? {
    trusted: saved.length > 0, clientIds: saved, expectedClientIds: saved, expectedLinkVersion: current?.linkVersion ?? "",
  }
  const picked = edit.trusted ? edit.clientIds : []
  const pickedSet = new Set(picked)
  const original = edit.expectedClientIds
  const changed = picked.length !== original.length || original.some((id) => !pickedSet.has(id))
  const adds = picked.some((id) => !original.includes(id))
  const showLimited = current !== undefined && picked.length >= current.limit
  const matches = filter.trim().toLocaleLowerCase()
  const options = current?.choices.filter((one) =>
    !matches || one.name.toLocaleLowerCase().includes(matches) || one.interfaceName.toLocaleLowerCase().includes(matches)) ?? []

  function reset() {
    setDraft(null)
    setError(null)
    setFilter("")
  }

  async function save() {
    if (pending || current === undefined || !changed || (edit.trusted && picked.length === 0)) { return }
    setConfirm(false)
    setPending(true)
    setError(null)
    try {
      const result = await saveFederationReplication(serverId, picked, original, edit.expectedLinkVersion)
      await cache.cancelQueries({ queryKey: replicationKey(serverId) })
      cache.setQueryData<FederationReplication>(replicationKey(serverId), (previous) =>
        previous && { ...previous, clientIds: result.clientIds })
      setCreated(result.links)
      reset()
      void cache.invalidateQueries({ queryKey: replicationKey(serverId) })
    } catch (failure) {
      setError(failure)
      void query.refetch()
    } finally {
      setPending(false)
    }
  }

  function toggle(clientId: number) {
    setDraft({
      ...edit,
      clientIds: pickedSet.has(clientId) ? picked.filter((id) => id !== clientId) : [...picked, clientId],
    })
  }

  return <section className={`min-w-0 space-y-3 p-4 ${card}`} aria-labelledby={heading} aria-busy={pending}>
    <h2 id={heading} className="text-sm font-semibold text-ink">{t("federation.replication")}</h2>
    {!current && <p role={query.error ? "alert" : "status"} className={query.error ? "text-sm text-alarm" : "text-sm text-muted"}>
      {t(query.error ? complaint(query.error) : "apiTokens.loading")}
    </p>}
    {current && <>
      <Switch id={`${heading}-trust`} caption={t("federation.trustedServer")} value={edit.trusted} disabled={pending}
        onChange={(trusted) => setDraft({ ...edit, trusted })} />
      {edit.trusted && <fieldset className="min-w-0 space-y-2" disabled={pending}>
        <legend className={label}>{t("federation.replicaOptions", { count: picked.length, limit: current.limit })}</legend>
        {current.choices.length > 8 && <input type="search" aria-label={t("action.search")} placeholder={t("action.search")}
          value={filter} onChange={(event) => setFilter(event.target.value)} className={field} />}
        {options.length > 0 ? <ul className="max-h-64 divide-y divide-line overflow-y-auto rounded-lg border border-line">
          {options.map((one) => {
            const active = pickedSet.has(one.clientId)
            return <li key={one.clientId}>
              <label className="flex items-center gap-2 px-3 py-2 text-sm text-ink">
                <input type="checkbox" className="size-4 shrink-0 accent-brand"
                  checked={active} disabled={!active && (!one.available || showLimited)}
                  onChange={() => toggle(one.clientId)} />
                <span className="min-w-0 break-words">
                  {one.name} <span className="text-xs text-muted">{one.interfaceName}
                    {!one.available && ` · ${t("clientInfo.unavailable")}`}
                  </span>
                </span>
              </label>
            </li>
          })}
        </ul> : <p className="text-sm text-muted">{t("federation.noReplicaConfigurations")}</p>}
      </fieldset>}
      {error !== null && <p role="alert" className="text-sm text-alarm">{t(complaint(error))}</p>}
      {(draft !== null || pending) && <div className="flex flex-wrap justify-end gap-2">
        <button type="button" className={secondary} disabled={pending} onClick={reset}>{t("apiTokens.cancel")}</button>
        <button type="button" className={`flex items-center gap-2 ${primary}`}
          disabled={pending || !changed || (edit.trusted && picked.length === 0)}
          onClick={() => adds ? setConfirm(true) : void save()}>
          {pending && <Glyph name="refresh" className="size-4 motion-safe:animate-spin" />}
          {t(pending ? "federation.savingReplicas" : "outbounds.save")}
        </button>
      </div>}
    </>}
    {confirm && <Dialog title={t("federation.confirmReplicas")} onClose={() => setConfirm(false)} actions={<>
      <button type="button" className={secondary} onClick={() => setConfirm(false)}>{t("apiTokens.cancel")}</button>
      <button type="button" className={primary} onClick={() => void save()}>{t("federation.shareConfigs")}</button>
    </>}>
      <p className="break-all">{address}</p>
      <p className="mt-2">{t("federation.replicaSecrets")}</p>
    </Dialog>}
    {created.length > 0 && <Dialog title={t("federation.replicaLinks")} onClose={() => setCreated([])} actions={
      <button type="button" className={primary} onClick={() => setCreated([])}>{t("apiTokens.done")}</button>
    }>
      <div className="max-h-[55vh] space-y-3 overflow-y-auto">
        <p>{t("federation.replicaLinksOnce")}</p>
        {created.map((link) => <ReplicaLink key={link.clientId} url={link.url}
          name={current?.choices.find((one) => one.clientId === link.clientId)?.name ?? `#${link.clientId}`} />)}
      </div>
    </Dialog>}
  </section>
}

function ReplicaLink({ url, name }: { url: string; name: string }) {
  const t = useText()
  const id = useId()
  const input = useRef<HTMLInputElement>(null)
  const [copied, setCopied] = useState(false)

  async function copy() {
    try {
      await navigator.clipboard.writeText(url)
      setCopied(true)
    } catch {
      input.current?.focus()
      input.current?.select()
    }
  }

  return <div className="space-y-1">
    <label htmlFor={id} className={label}>{name}</label>
    <div className="flex min-w-0 flex-wrap items-center gap-2">
      <input id={id} ref={input} className={`min-w-0 flex-1 font-mono ${field}`} value={url} readOnly spellCheck={false} />
      <button type="button" className={tool} onClick={() => void copy()} aria-live="polite">
        {t(copied ? "apiTokens.copied" : "apiTokens.copy")}
      </button>
    </div>
  </div>
}
