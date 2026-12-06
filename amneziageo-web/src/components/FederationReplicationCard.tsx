import { useId, useRef, useState } from "react"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { replicationKey, saveFederationReplication, useFederationReplication } from "@/api/federation"
import type { FederationReplicaChoice, FederationReplicaGroup, FederationReplicaGroupSelection, FederationReplicaLink,
  FederationReplication, FederationReplicationRole, FederationReplicationView } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { Glyph } from "@/components/Glyph"
import { card, field, label, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

interface ReplicationDraft {
  clientIds: number[]
  groups: FederationReplicaGroupSelection[]
  expectedClientIds: number[]
  expectedGroupIds: string[]
  expectedLinkVersion: string
}

export function FederationReplicationCard({ serverId, address, role, view }: {
  serverId: string
  address: string
  role: FederationReplicationRole
  view: FederationReplicationView
}) {
  const t = useText()
  const heading = useId()
  const query = useFederationReplication(serverId, role, view)
  const cache = useQueryClient()
  const key = replicationKey(serverId, role, view)
  const publicOnly = view === "public"
  const title = publicOnly
    ? role === "configs" ? "federation.publicConfigs" : "federation.publicSubscriptions"
    : role === "configs" ? "federation.configReplication" : "federation.replication"
  const linksTitle = publicOnly ? "federation.replicaPublicLinks"
    : role === "configs" ? "federation.replicaConfigLinks" : "federation.replicaLinks"
  const [draft, setDraft] = useState<ReplicationDraft | null>(null)
  const [filter, setFilter] = useState("")
  const [confirm, setConfirm] = useState(false)
  const [created, setCreated] = useState<FederationReplicaLink[]>([])
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)

  const current = query.data
  const saved = current?.clientIds ?? []
  const availableGroups = current?.groups ?? []
  const savedGroups = availableGroups.filter((one) => one.grantId !== null)
  const edit = draft ?? {
    clientIds: saved,
    groups: savedGroups.map(selection),
    expectedClientIds: saved,
    expectedGroupIds: savedGroups.flatMap((one) => one.grantId ?? []),
    expectedLinkVersion: current?.linkVersion ?? "",
  }
  const { clientIds: picked, groups } = edit
  const pickedSet = new Set(picked)
  const groupKeys = new Set(groups.map(groupKey))
  const original = edit.expectedClientIds
  const adds = picked.some((id) => !original.includes(id)) || groups.some((one) => one.grantId === null)
  const changed = adds || picked.length !== original.length || groups.length !== edit.expectedGroupIds.length
  const count = picked.length + groups.length
  const showLimited = current !== undefined && count >= current.limit
  const matches = filter.trim().toLocaleLowerCase()
  const options = current?.choices.filter(matchesFilter) ?? []
  const groupOptions = availableGroups.filter((one) => !matches || one.members.some(matchesFilter))

  function matchesFilter(one: FederationReplicaChoice) {
    return !matches || one.name.toLocaleLowerCase().includes(matches) || one.interfaceName.toLocaleLowerCase().includes(matches)
  }

  function reset() {
    setDraft(null)
    setError(null)
    setFilter("")
  }

  async function save() {
    if (pending || current === undefined || !changed) { return }
    setConfirm(false)
    setPending(true)
    setError(null)
    try {
      const result = await saveFederationReplication(serverId, role, view, picked, original, edit.expectedLinkVersion,
        groups, edit.expectedGroupIds)
      await cache.cancelQueries({ queryKey: key })
      cache.setQueryData<FederationReplication>(key, (previous) =>
        previous && { ...previous, clientIds: result.clientIds, groups: result.groups })
      setCreated(result.links)
      reset()
      void cache.invalidateQueries({ queryKey: replicationKey(serverId, role) })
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

  function toggleGroup(group: FederationReplicaGroup) {
    const key = groupKey(group)
    setDraft({
      ...edit,
      groups: groupKeys.has(key) ? groups.filter((one) => groupKey(one) !== key) : [...groups, selection(group)],
    })
  }

  return <section className={`min-w-0 space-y-3 p-4 ${card}`} aria-labelledby={heading} aria-busy={pending}>
    <h2 id={heading} className="text-sm font-semibold text-ink">{t(title)}</h2>
    {!current && <p role={query.error ? "alert" : "status"} className={query.error ? "text-sm text-alarm" : "text-sm text-muted"}>
      {t(query.error ? complaint(query.error) : "apiTokens.loading")}
    </p>}
    {current && <>
      <fieldset className="min-w-0 space-y-2" disabled={pending}>
        <legend className={label}>{t("federation.replicaOptions", { count, limit: current.limit })}</legend>
        {current.choices.length + availableGroups.length > 8 && <input type="search" aria-label={t("action.search")} placeholder={t("action.search")}
          value={filter} onChange={(event) => setFilter(event.target.value)} className={field} />}
        {groupOptions.length > 0 && <div>
          <h3 className={label}>{t("federation.replicaGroups")}</h3>
          <ul className="mt-1 max-h-64 divide-y divide-line overflow-y-auto rounded-lg border border-line">
            {groupOptions.map((one) => {
              const key = groupKey(one)
              const active = groupKeys.has(key)
              return <li key={key}>
                <label className="flex items-start gap-2 px-3 py-2 text-sm text-ink">
                  <input type="checkbox" className="mt-0.5 size-4 shrink-0 accent-brand"
                    checked={active} disabled={!active && (!one.available || showLimited)}
                    onChange={() => toggleGroup(one)} />
                  <span className="min-w-0 break-words">
                    {one.members.length > 0 ? one.members.map((member) => member.name).join(", ") :
                      t("clientInfo.unavailable")}
                    {one.members.length > 0 && <span className="block text-xs text-muted">
                      {t("federation.replicaGroupCount", { count: one.members.length })}
                      {!one.available && ` · ${t("clientInfo.unavailable")}`}
                    </span>}
                  </span>
                </label>
              </li>
            })}
          </ul>
        </div>}
        {options.length > 0 && <div>
          {availableGroups.length > 0 && <h3 className={`mb-1 ${label}`}>{t("federation.replicaProfiles")}</h3>}
          <ul className="max-h-64 divide-y divide-line overflow-y-auto rounded-lg border border-line">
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
          </ul>
        </div>}
        {options.length === 0 && groupOptions.length === 0 &&
          <p className="text-sm text-muted">{t("federation.noReplicaConfigurations")}</p>}
      </fieldset>
      {error !== null && <p role="alert" className="text-sm text-alarm">{t(complaint(error))}</p>}
      {(draft !== null || pending) && <div className="flex flex-wrap justify-end gap-2">
        <button type="button" className={secondary} disabled={pending} onClick={reset}>{t("apiTokens.cancel")}</button>
        <button type="button" className={`flex items-center gap-2 ${primary}`}
          disabled={pending || !changed || count > current.limit}
          onClick={() => adds ? setConfirm(true) : void save()}>
          {pending && <Glyph name="refresh" className="size-4 motion-safe:animate-spin" />}
          {t(pending ? "federation.savingReplicas" : "outbounds.save")}
        </button>
      </div>}
    </>}
    {confirm && <Dialog title={t(publicOnly ? "federation.confirmPublicReplicas" : "federation.confirmReplicas")} onClose={() => setConfirm(false)} actions={<>
      <button type="button" className={secondary} onClick={() => setConfirm(false)}>{t("apiTokens.cancel")}</button>
      <button type="button" className={primary} onClick={() => void save()}>{t("federation.shareConfigs")}</button>
    </>}>
      <p className="break-all">{address}</p>
      <p className="mt-2">{t(publicOnly ? "federation.replicaPublicFields" : "federation.replicaSecrets")}</p>
      {groups.some((one) => one.grantId === null) && <p className="mt-2">{t("federation.replicaGroupScope")}</p>}
    </Dialog>}
    {created.length > 0 && <Dialog title={t(linksTitle)} onClose={() => setCreated([])} actions={
      <button type="button" className={primary} onClick={() => setCreated([])}>{t("apiTokens.done")}</button>
    }>
      <div className="max-h-[55vh] space-y-3 overflow-y-auto">
        <p>{t("federation.replicaLinksOnce")}</p>
        {created.map((link) => <ReplicaLink key={link.groupId ?? link.clientId} url={link.url}
          name={(link.groupId ? availableGroups.find((one) => one.grantId === link.groupId)?.members
            .map((member) => member.name).join(", ") :
            current?.choices.find((one) => one.clientId === link.clientId)?.name) || `#${link.clientId}`} />)}
      </div>
    </Dialog>}
  </section>
}

function groupKey(group: FederationReplicaGroupSelection) {
  return group.grantId ?? `new-${group.anchorClientId}`
}

function selection(group: FederationReplicaGroup): FederationReplicaGroupSelection {
  const { anchorClientId, grantId, version } = group
  return { anchorClientId, grantId, version }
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
