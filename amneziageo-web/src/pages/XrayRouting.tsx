import { useState } from "react"
import { routingNotice, useApplyXrayRouting, useXrayRoutingPreview } from "@/api/xrayRouting"
import type { XrayRoutingPreview } from "@/api/xrayRouting"
import { RequestProblem } from "@/components/RequestProblem"
import { card, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

const issueKeys: Record<string, TextKey> = {
  "no-inbounds": "xrayRouting.noInbounds",
  "routing-script": "xrayRouting.script",
  "outbounds-empty": "xrayRouting.noOutbounds",
  "inbound-unavailable": "xrayRouting.inboundUnavailable",
  "client-unavailable": "xrayRouting.clientUnavailable",
  "proxy-choice": "xrayRouting.proxyChoice",
  "resolver-unavailable": "xrayRouting.resolverUnavailable",
  "resolver-conflict": "xrayRouting.resolverConflict",
  "resolver-scope": "xrayRouting.resolverScope",
  "domain-strategy": "xrayRouting.domainStrategy",
  "remote-outbound": "xrayRouting.remoteOutbound",
  "balance-strategy": "xrayRouting.balanceStrategy",
  "shared-priority": "xrayRouting.sharedPriority",
  sniffing: "xrayRouting.sniffing",
}

export function XrayRouting() {
  const t = useText()
  const [enabled, setEnabled] = useState(true)
  const preview = useXrayRoutingPreview(enabled)
  const apply = useApplyXrayRouting()
  const data = preview.data
  const notice = routingNotice(data)

  function choose(value: boolean) {
    apply.reset()
    setEnabled(value)
  }

  return <div className="mt-4 flex flex-col gap-4">
    <div className={`space-y-3 p-4 ${card}`}>
      <div className="flex flex-wrap items-center justify-between gap-3">
        {data && <div className="font-semibold">{t(data.enabled ? "xrayRouting.active" : "xrayRouting.inactive")}</div>}
        <button type="button" className={secondary} disabled={preview.isFetching || apply.isPending}
          onClick={() => { apply.reset(); void preview.refetch() }}>{t("xrayClient.refresh")}</button>
      </div>
      {preview.isFetching && <div role="status">{t("page.loading")}</div>}
      {preview.error !== null && <div role="alert" className="text-alarm"><RequestProblem error={preview.error} /></div>}
      {data && <>
        <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-sm">
          <span>{t("xrayRouting.local")}</span>
          <span className="text-muted">{data.inbounds.map((inbound) => inbound.name).join(", ")}</span>
        </div>
        {notice && <div role="status" className={notice === "xrayRouting.pending" ? "text-sm text-muted" : "text-sm text-alarm"}>{t(notice)}</div>}
        <Diff data={data} />
        {data.issues.length > 0 && <ul className="space-y-1 text-sm">
          {data.issues.map((issue) => <li key={JSON.stringify(issue)} className={issue.blocking ? "text-alarm" : "text-muted"}>
            {t(issueKeys[issue.code] ?? "xrayRouting.incompatible")}{issue.detail && ` · ${issue.detail}`}
          </li>)}
        </ul>}
        <div className="grid gap-2 sm:grid-cols-2">
          <button type="button" className={secondary} disabled={apply.isPending || !data.enabled && enabled}
            onClick={() => choose(!enabled)}>{t(enabled ? "xrayRouting.previewRemoval" : "xrayRouting.previewApply")}</button>
          <button type="button" className={primary}
            disabled={!data.canApply || preview.isFetching || preview.isError || apply.isPending}
            onClick={() => apply.mutate({ revision: data.revision, enabled })}>
            {t(enabled ? "xrayRouting.apply" : "xrayRouting.remove")}
          </button>
        </div>
      </>}
      {apply.isSuccess && !notice && <div role="status">{t(enabled ? "xrayRouting.applied" : "xrayRouting.removed")}</div>}
      {apply.error !== null && <div role="alert" className="text-alarm"><RequestProblem error={apply.error} /></div>}
    </div>
  </div>
}

function Diff({ data }: { data: XrayRoutingPreview }) {
  const t = useText()
  const rows = [
    { key: "xrayRouting.added", changes: data.added },
    { key: "xrayRouting.changed", changes: data.changed },
    { key: "xrayRouting.deleted", changes: data.removed },
  ] as const
  return <div className="grid gap-2 sm:grid-cols-3">
    {rows.map(({ key, changes }) => <details key={key} className="min-w-0 rounded-lg border border-line p-2 text-sm">
      <summary>{t(key, { count: String(changes.length) })}</summary>
      <ul className="mt-1 list-inside list-disc break-all text-muted">
        {changes.map((name) => <li key={name}>{name}</li>)}
      </ul>
    </details>)}
  </div>
}
