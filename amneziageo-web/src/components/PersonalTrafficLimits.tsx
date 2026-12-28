import { complaintCode } from "@/api/auth"
import { useTrafficWrite } from "@/api/personalTraffic"
import type { TrafficRow } from "@/api/personalTraffic"
import { Dialog } from "@/components/Dialog"
import { RequestProblem } from "@/components/RequestProblem"
import { TrafficLimitsFields } from "@/components/TrafficLimitsFields"
import { canWrite } from "@/components/personalTraffic"
import { danger, primary, secondary, tool, toolRisky } from "@/components/styles"
import { bitsPerMegabit } from "@/components/trafficLimits"
import { useTrafficLimits } from "@/components/useTrafficLimits"
import { bytes } from "@/format"
import { useLanguage, useText } from "@/i18n"

export interface TrafficDraft {
  action: "reset" | "save"
  row: TrafficRow
  label: string
}

export type EditLimits = (draft: TrafficDraft) => void

export function CurrentLimits({ row, label, edit }: { row: TrafficRow; label: string; edit?: EditLimits }) {
  const language = useLanguage()
  const t = useText()
  const limits = row.limits?.enabled ? row.limits : null
  const metered = limits && limits.quotaBytes > 0
  const rates = limits && (limits.downloadBitsPerSecond || limits.uploadBitsPerSecond)
  const speed = (value: number) => value === 0 ? t("clients.noLimit")
    : (value / bitsPerMegabit).toLocaleString(language, { maximumFractionDigits: 6 })
  const writable = row.editable && edit
  if (!metered && !rates && !writable) return null

  return <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
    <div className="min-w-0 space-y-1">
      {metered && <div className="flex flex-wrap gap-x-3 gap-y-1 wrap-anywhere">
        <span className="font-medium">{t("traffic.currentQuota")} · {t(`trafficLimits.${limits.period}`)} UTC</span>
        <span>{t("trafficLimits.used")} · {t("clients.usedOf", {
          used: bytes(t, row.usedBytes), limit: bytes(t, limits.quotaBytes),
        })}</span>
        <span>{t("trafficLimits.remaining")} · {row.remainingBytes === null ? "—" : bytes(t, row.remainingBytes)}</span>
        {row.remainingBytes === 0 && <span className="text-warn">
          {t(limits.quotaAction === "block" ? "trafficLimits.quotaBlocked" : "trafficLimits.throttled")}
        </span>}
      </div>}
      {!!rates && <div className="flex flex-wrap gap-x-3 gap-y-1 wrap-anywhere">
        <span>{t("trafficLimits.download")} · {speed(limits.downloadBitsPerSecond)}</span>
        <span>{t("trafficLimits.upload")} · {speed(limits.uploadBitsPerSecond)}</span>
      </div>}
    </div>
    {writable && <div className="ml-auto flex flex-wrap gap-2">
      {metered && <button type="button" className={toolRisky} aria-label={`${t("trafficLimits.reset")} · ${label}`}
        onClick={() => edit({ action: "reset", row, label })}>{t("trafficLimits.reset")}</button>}
      <button type="button" className={tool} aria-label={`${t("trafficLimits.title")} · ${label}`}
        onClick={() => edit({ action: "save", row, label })}>{t("trafficLimits.title")}</button>
    </div>}
  </div>
}

export function LimitsDialog({ ownerId, draft, current, close }: {
  ownerId: string; draft: TrafficDraft; current?: TrafficRow; close: () => void
}) {
  const t = useText()
  const { row, action, label } = draft
  const reset = action === "reset"
  const write = useTrafficWrite(ownerId)
  const limits = useTrafficLimits(row.limits)
  const code = complaintCode(write.error)
  const stale = !canWrite(row, current) || code === "personal-stale" || code === "personal-missing"
  const disabled = stale || write.isPending || (!reset && (!limits.changed || !limits.valid))
  const cancel = () => { if (!write.isPending) close() }

  function submit() {
    if (disabled) return
    if (reset) write.mutate({ action, row }, { onSuccess: close })
    else if (limits.value) write.mutate({ action, row, limits: limits.value }, { onSuccess: close })
  }

  return <Dialog wide={!reset} title={t(reset ? "traffic.reset" : "trafficLimits.title")} onClose={cancel} actions={
    <div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} disabled={write.isPending} onClick={cancel}>{t("action.cancel")}</button>
      <button type="button" className={reset ? danger : primary} disabled={disabled} onClick={submit}>
        {t(write.isPending ? "clients.busy" : reset ? "trafficLimits.reset" : "clients.save")}
      </button>
    </div>
  }>
    <div className="space-y-3">
      <p className="font-medium wrap-anywhere">{label}</p>
      {!reset && <div className="grid gap-3 sm:grid-cols-2">
        <TrafficLimitsFields id="personal-limits" input={limits.input} onChange={(input) => {
          write.reset()
          limits.setInput(input)
        }} faults={limits.faults} readOnly={stale || write.isPending} />
      </div>}
      {(stale || write.error) && <div role="alert" className="text-alarm">
        {stale ? t("traffic.stale") : code === "personal-invalid"
          ? t("traffic.badLimits") : <RequestProblem error={write.error} />}
      </div>}
    </div>
  </Dialog>
}
