import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { complaintCode } from "@/api/auth"
import { previewChange, useApplyChange } from "@/api/personal"
import type { Draft, Preview } from "@/api/personal"
import { Dialog } from "@/components/Dialog"
import { ProfileRow, Priority } from "@/components/PersonalParts"
import { RequestProblem } from "@/components/RequestProblem"
import { card, danger, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { byPriority, targetKey } from "@/components/personal"

export function PersonalReview({ draft, close, saved, reload }: {
  draft: Draft
  close: () => void
  saved: () => void
  reload: () => Promise<void>
}) {
  const t = useText()
  const apply = useApplyChange()
  const [replaced, setReplaced] = useState(false)
  const [loading, setLoading] = useState(false)
  const preview = useQuery({
    queryKey: ["personal-preview", draft],
    queryFn: ({ signal }) => previewChange(draft, signal),
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
    gcTime: 0,
    retry: false,
  })
  const error = preview.error ?? apply.error
  const outdated = complaintCode(error) === "personal-changed"
  const pending = preview.isFetching || apply.isPending || loading
  const cancel = () => { if (!apply.isPending && !loading) close() }
  const risky = draft.kind === "device" ? !draft.allowed : !!preview.data?.changes.some((one) => one.action === "revoke")

  function confirm() {
    if (pending || !preview.data || error) return
    apply.mutate({ draft, confirmation: preview.data.confirmation }, {
      onSuccess: saved,
      onError: (failure) => {
        if (complaintCode(failure) === "personal-stale") {
          setReplaced(true)
          apply.reset()
          void preview.refetch()
        }
      },
    })
  }

  return <Dialog wide title={t("personal.review")} onClose={cancel} actions={
    <div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} disabled={loading || apply.isPending} onClick={cancel}>{t("action.cancel")}</button>
      {outdated ? <button type="button" className={primary} disabled={pending} onClick={() => {
        setLoading(true)
        void reload().finally(() => setLoading(false))
      }}>{t("personal.reload")}</button> :
        <button type="button" className={risky ? danger : primary} disabled={pending || !preview.data || !!error} onClick={confirm}>
          {t(apply.isPending ? "clients.busy" : "personal.apply")}
        </button>}
    </div>
  }>
    {preview.isFetching && <div role="status">{t("page.loading")}</div>}
    {error ? <div role="alert" className="text-alarm"><RequestProblem error={error} /></div> :
      preview.data && !preview.isFetching && <div className="space-y-3">
        {replaced && <div className="rounded-lg bg-warn-soft p-3 text-warn" role="alert">{t("personal.stale")}</div>}
        <Impact draft={draft} preview={preview.data} />
      </div>}
  </Dialog>
}

function Impact({ draft, preview }: { draft: Draft; preview: Preview }) {
  const t = useText()
  const changes = preview.changes
  const owner = draft.kind !== "template" ? preview.owners.find((row) => row.id === draft.ownerId) : undefined
  const device = draft.kind === "device" ? owner?.devices.find((row) => row.id === draft.deviceId) : undefined
  const manual = draft.kind === "owner" ? draft.adoptedPriorities ?? [] : []

  return <>
    <div className="space-y-1 wrap-anywhere">
      {draft.kind === "owner" && <>
        <div className="font-semibold">{draft.name}</div>
        <div>{t("personal.access")} · {t(draft.enabled ? "personal.on" : "personal.off")}</div>
        <div>{t("personal.routesOnDemand")} · {t(draft.routesOnDemand ? "personal.on" : "personal.off")}</div>
        <div>{t("personal.published")} · {t(draft.published ? "personal.on" : "personal.off")}</div>
        <div>{t("personal.limit")} · {draft.deviceLimit || t("personal.unlimited")}</div>
      </>}
      {draft.kind !== "device" && <div>{t("clients.template")} · {preview.templateName || t("clients.noTemplate")}</div>}
      {draft.kind === "device" && <div className="font-semibold">
        {owner?.name} / {device?.name} · {t(draft.allowed ? "personal.allow" : "personal.revoke")}
      </div>}
      <div>{t("personal.impact", { owners: preview.ownerCount, devices: preview.deviceCount })}</div>
    </div>
    <div className="grid grid-cols-3 gap-2">
      {(["create", "update", "revoke"] as const).map((action) => (
        <div key={action} className={`rounded-lg px-1 py-2 text-center ${action === "revoke" ? "bg-alarm-soft text-alarm" : "bg-hover"}`}>
          <div className="text-lg font-semibold">{changes.filter((one) => one.action === action).length}</div>
          <div className="text-xs wrap-anywhere">{t(`personal.change.${action}`)}</div>
        </div>
      ))}
    </div>
    {changes.length > 0 && <div className={`divide-y divide-line ${card}`}>
      {changes.map((one) => {
        const client = preview.owners.find((row) => row.id === one.ownerId)
        const member = client?.devices.find((row) => row.id === one.deviceId)
        return <div key={one.deviceId + targetKey(one)}>
          <div className="flex flex-wrap justify-between gap-1 px-4 pt-3">
            <span className="min-w-0 font-semibold wrap-anywhere">{client?.name ?? one.ownerId} / {member?.name ?? one.deviceId}</span>
            <span className={one.action === "revoke" ? "text-alarm" : "text-brand-ink"}>{t(`personal.change.${one.action}`)}</span>
          </div>
          <ProfileRow interfaces={preview.interfaces} item={one}>
            {one.active && <span className="text-good">{t("personal.active")}</span>}
            {one.queued && <span className="text-warn">{t("personal.queued")}</span>}
            {one.action !== "revoke" && <Priority value={one.priority} />}
          </ProfileRow>
        </div>
      })}
    </div>}
    {draft.kind !== "device" && (preview.effective.length > 0 || !manual.length) && <>
      <h3 className="font-medium">{t("personal.result")}</h3>
      <div className={`divide-y divide-line ${card}`}>
        {byPriority(preview.effective).map((one) => <ProfileRow key={targetKey(one)} interfaces={preview.interfaces} item={one}>
          <Priority value={one.priority} />
        </ProfileRow>)}
        {preview.effective.length === 0 && <div className="p-3 text-muted">{t("personal.noProfiles")}</div>}
      </div>
    </>}
    {manual.length > 0 && <>
      <h3 className="font-medium">{t("adoption.assigned")}</h3>
      <div className={`divide-y divide-line ${card}`}>
        {byPriority(manual).map((one) => <ProfileRow key={targetKey(one)} interfaces={preview.interfaces} item={one}>
          <Priority value={one.priority} />
        </ProfileRow>)}
      </div>
    </>}
  </>
}
