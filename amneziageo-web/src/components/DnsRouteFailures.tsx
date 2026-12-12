import { CheckSpinner } from "@/components/CheckSpinner"
import { Link } from "react-router-dom"
import type { DnsRouteFailure } from "@/api/dns"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

const sourceNames: Record<DnsRouteFailure["source"]["kind"], TextKey> = {
  outbound: "routing.linkedServer",
  balancer: "dns.routeBalancer",
  entry: "routing.rule",
  rule: "routing.addressSet",
  system: "dns.system",
}

export function DnsRouteFailures({ failures, mayReadJournal, checking }: {
  checking: boolean
  failures: DnsRouteFailure[]
  mayReadJournal: boolean
}) {
  const t = useText()
  if (failures.length === 0) {
    return null
  }

  return (
    <section aria-labelledby="service-dns-issues-heading" className="rounded-lg border border-line px-3 py-2">
      <h3 id="service-dns-issues-heading" className="text-sm font-medium text-ink">{t("dns.routeIssues")}</h3>
      <ul className="divide-y divide-line">
        {failures.map((failure) => {
          const warning = failure.severity === "warning"
          const tone = warning ? "text-warn" : "text-alarm"
          const to = mayReadJournal && failure.journalReference !== null
            ? `/settings/diagnostics?entry=${encodeURIComponent(failure.journalReference)}`
            : null
          const action = t("dns.openJournal")
          const source = t(sourceNames[failure.source.kind])
          const title = failure.source.name === "" ? source : `${source} · ${failure.source.name}`
          const path = failure.outbound !== null && failure.outbound !== failure.source.name
            ? t("dns.routeVia", { name: failure.outbound })
            : ""

          return (
            <li key={failure.key} className="flex items-start justify-between gap-3 py-2 text-sm last:pb-0">
              <div className="min-w-0 wrap-anywhere">
                <div className="text-ink">{title}</div>
                {(path !== "" || failure.servers.length > 0) && (
                  <div className="text-xs text-muted">{[path, failure.servers.join(", ")].filter(Boolean).join(" · ")}</div>
                )}
                <div className={`text-xs ${tone}`}>
                  {t(warning ? "dns.routeWarning" : "dns.routeUnavailable")} · {failure.detail} {checking && <CheckSpinner />}
                </div>
              </div>
              {to !== null && (
                <Link to={to} aria-label={`${action} ${title}`}
                  className="shrink-0 text-xs text-brand-ink hover:text-brand-lit">{action}</Link>
              )}
            </li>
          )
        })}
      </ul>
    </section>
  )
}
