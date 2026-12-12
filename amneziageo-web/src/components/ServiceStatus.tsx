import { Link } from "react-router-dom"
import { useComponents, useEmbedded } from "@/api/components"
import { ComponentStatus } from "@/components/ComponentStatus"
import { federationRoles } from "@/components/federationWords"
import { CopyCommand } from "@/components/CopyCommand"
import { complaint, reason } from "@/api/auth"
import { useConfigs } from "@/api/configs"
import type { Config } from "@/api/configs"
import { useFailure } from "@/api/failure"
import { CheckSpinner } from "@/components/CheckSpinner"
import { Glyph } from "@/components/Glyph"
import { rechecking, useCheckServices, useServices } from "@/api/overview"
import type { ServiceFault, ServiceHealth } from "@/api/overview"
import { scopes } from "@/api/scopes"
import { certificateWhy } from "@/components/certificateWords"
import { DnsRouteFailures } from "@/components/DnsRouteFailures"
import { serviceInstalled, serviceTitle } from "@/components/serviceWords"
import { card } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import type { Text, TextKey } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

const serviceParts: Record<string, TextKey> = {
  hello: "services.partHello",
  speed: "services.partSpeed",
  websocket: "services.partWebSocket",
  subscription: "services.partSubscription",
}

const serviceFaults: Record<string, TextKey> = {
  "no-host": "services.noHost",
  "interface-down": "services.interfaceDown",
  "port-refused": "services.portRefused",
  "port-closed": "services.portClosed",
  "front-down": "services.frontDown",
  "front-fell": "services.frontFell",
  "front-deaf": "services.frontDeaf",
  "no-endpoint": "services.noEndpoint",
  "resolver-down": "services.resolverDown",
  "resolver-way": "services.resolverWay",
  "ufw-dns-closed": "services.ufwDnsClosed",
  "ufw-forward-closed": "services.ufwForwardClosed",
  "ufw-dns-missing-allow": "services.ufwDnsMissing",
  "ufw-forward-missing-allow": "services.ufwForwardMissing",
  "certificate-unreadable": "services.certificateUnreadable",
  "updates-directory": "services.updatesDirectory",
  "updates-address": "services.updatesAddress",
}

const serviceRow =
  "grid grid-cols-[14px_240px_minmax(0,1fr)_auto] items-baseline gap-x-2.5 gap-y-1 py-2 text-sm max-sm:grid-cols-[14px_minmax(0,1fr)_auto]"

const serviceLine = "col-start-3 wrap-anywhere max-sm:col-span-2 max-sm:col-start-2"

const serviceLink = "col-start-4 row-start-1 text-xs text-brand-ink hover:text-brand-lit max-sm:col-start-3"

export function ServiceStatus({ issuesOnly = false }: { issuesOnly?: boolean }) {
  const t = useText()
  const language = useLanguage()
  const user = useAppSelector((s) => s.auth.user)
  const query = useServices(true)
  const check = useCheckServices()
  const failed = useFailure(query)
  const report = query.data
  const busy = check.isPending || !!report?.checking?.length
  const embedded = useEmbedded()
  const reported = report?.services.filter((one) => serviceInstalled(one.kind, embedded)) ?? []
  const configs = useConfigs(holds(user, scopes.manageInterfaces) && reported.some((one) => one.kind === "endpoint")).data ?? []
  const dnsFailures = embedded("amnezia") ? report?.dnsFailures ?? [] : []
  const services = issuesOnly
    ? reported.filter((one) => one.faults.length > 0 || one.notes.length > 0 || (one.kind === "dns" && dnsFailures.length > 0))
    : report && report.panelPort > 0 && !reported.some((one) => one.kind === "panel")
      ? [panelService(report.panelPort, report.checked), ...reported]
      : reported

  const refresh = (
    <button type="button" className="inline-flex items-center gap-1.5 rounded px-2 py-1 text-xs text-brand-ink hover:bg-hover"
      onClick={() => check.mutate()} disabled={check.isPending} aria-busy={busy}>
      {busy ? <CheckSpinner /> : <Glyph name="refresh" className="size-3.5" />}
      {t(busy ? "services.checking" : "services.check")}
    </button>
  )

  if (issuesOnly && services.length === 0 && dnsFailures.length === 0 && failed === null && !check.isError) {
    return <div className="-my-2 flex justify-end">{refresh}</div>
  }

  return (
    <section
      id={issuesOnly ? "service-issues" : undefined}
      aria-labelledby={issuesOnly ? "service-issues-heading" : undefined}
      aria-label={issuesOnly ? undefined : t("services.title")}
      className={issuesOnly ? "scroll-mt-18" : "mt-4"}
    >
      <div className={`px-4 py-3 ${card}`}>
        <div className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1">
          {issuesOnly && (
            <h2 id="service-issues-heading" className="text-sm font-medium text-ink">
              <Link to="/settings/diagnostics?tab=services" className="hover:text-brand-ink hover:underline">
                {t("services.issues")}
              </Link>
            </h2>
          )}
          <div className="ml-auto flex items-center gap-2">
            {report?.checked && (
              <span className="ml-auto text-xs text-faint">
                {t("services.checked", { time: new Date(report.checked).toLocaleTimeString(language) })}
              </span>
            )}
            {refresh}
          </div>
        </div>
        {!issuesOnly && <LocalServices />}
        {check.isError && <div role="alert" className="text-sm text-alarm">{t("services.checkFailed")}</div>}
        {failed !== null && (
          <div className="flex flex-wrap items-baseline justify-between gap-2 py-2 text-sm text-alarm" role="alert">
            <span>{t(complaint(failed))}</span>
            {issuesOnly && (
              <Link to="/settings/diagnostics?tab=services" className="text-xs text-brand-ink hover:text-brand-lit">
                {t("services.title")}
              </Link>
            )}
          </div>
        )}

        {services.length > 0 ? (
          <div className="mt-1 divide-y divide-line">
            {services.map((one) => (
              <Service
                key={`${one.kind}:${one.proxyId ?? one.name}`}
                one={one}
                checking={check.isPending || rechecking(report, one.kind)}
                to={serviceTarget(one, configs, (scope) => holds(user, scope), issuesOnly)}
              />
            ))}
          </div>
        ) : !issuesOnly && failed === null && dnsFailures.length === 0 && (
          <div className="text-sm text-muted">
            {report?.checked ? t("services.empty") : t("page.loading")}
          </div>
        )}
        {dnsFailures.length > 0 && (
          <div className="mt-2">
            <DnsRouteFailures checking={check.isPending || rechecking(report, "routes")} failures={dnsFailures} mayReadJournal={holds(user, scopes.manageAccess)} />
          </div>
        )}
      </div>
    </section>
  )
}

function LocalServices() {
  const t = useText()
  const catalog = useComponents()
  const roles = ["amnezia", "updates", "subscriptions", "proxy"] as const
  const paths = { amnezia: "/", updates: "/updates", subscriptions: "/subscriptions", proxy: "/proxies" }

  if (catalog.error) {
    return <p role="alert" className="text-sm text-alarm">{t(complaint(catalog.error))}</p>
  }

  return (
    <dl className="mt-1 grid grid-cols-1 gap-2 sm:grid-cols-2 lg:grid-cols-4">
      {roles.map((role) => {
        const info = catalog.data?.[role]
        return info?.installed && (
          <div key={role} className="flex flex-wrap items-baseline justify-between gap-x-3 rounded-lg bg-hover px-3 py-2 text-sm">
            <dt><Link to={paths[role]} className="text-brand-ink hover:underline">{t(federationRoles[role])}</Link></dt>
            <dd><ComponentStatus state={info.state} /></dd>
          </div>
        )
      })}
    </dl>
  )
}

function panelService(port: number, checked: string | null): ServiceHealth {
  return {
    kind: "panel",
    name: "",
    ports: [{ protocol: "tcp", port }],
    shared: false,
    parts: [],
    faults: [],
    notes: [],
    until: null,
    since: checked ?? "",
  }
}

function serviceTarget(one: ServiceHealth, configs: Config[], may: (scope: string) => boolean, issuesOnly: boolean): string | null {
  switch (one.kind) {
    case "panel":
      return may(scopes.manageAccess) ? "/settings/server" : null
    case "subscription":
      return may(scopes.manageAccess) ? "/subscriptions" : null
    case "certificate":
      return may(scopes.manageAccess) ? "/settings/certificates" : null
    case "updates":
      return may(scopes.manageAccess) && may(scopes.manageClientUpdates) ? "/updates" : null
    case "dns": {
      const closed = one.faults.some((fault) => fault.code === "resolver-down")
        || one.notes.some((note) => note.code === "ufw-dns-closed")
      return may(scopes.manageRouting) && (!issuesOnly || closed) ? "/routing/dns" : null
    }
    case "proxy":
      return typeof one.proxyId === "number" && may(scopes.manageProxies) ? `/proxies/${one.proxyId}/edit` : null
    case "endpoint": {
      const config = configs.find((item) => item.name === one.name)

      return config !== undefined && may(scopes.manageInterfaces) ? `/interfaces/${config.id}/edit` : null
    }
    default:
      return null
  }
}

function Service({ one, to, checking }: { checking: boolean; one: ServiceHealth; to: string | null }) {
  const t = useText()
  const language = useLanguage()
  const down = one.faults.length > 0
  const tone = down ? "bg-alarm" : one.notes.length > 0 ? "bg-warn" : "bg-good"
  const title = serviceTitle(one, t)
  const facts = serviceFacts(one, t, language)

  return (
    <div className={serviceRow}>
      <span className={`size-2 self-center rounded-full ${tone}`} />
      <span className="truncate text-ink" title={title}>
        {title}
      </span>
      {to !== null && (
        <Link to={to} className={serviceLink}>
          {t("services.change")}
        </Link>
      )}
      {facts !== "" && <span className={`text-muted ${serviceLine}`}>{facts}</span>}
      {down && (
        <div className={`text-alarm ${serviceLine}`}>
          {serviceDown(one, t, language)} {checking && <CheckSpinner />}
          {one.faults.some(needsModule) && <CopyCommand command="sudo amneziageo-server" />}
        </div>
      )}
      {one.notes.map((note) => (
        <span key={note.code + ":" + note.detail} className={`text-warn ${serviceLine}`}>
          {serviceNote(note, t)} {checking && <CheckSpinner />}
        </span>
      ))}
    </div>
  )
}

function serviceFacts(one: ServiceHealth, t: Text, language: string): string {
  if (one.kind === "certificate") {
    return one.until !== null && one.faults.length === 0 ? t("services.until", { date: day(one.until, language) }) : ""
  }

  const ports = one.ports.map((port) => `${port.protocol} ${port.port}`)
  const place = ports.length > 0 ? ports.join(", ") : one.kind === "subscription" ? t("services.onEndpoints") : ""
  const parts = one.kind === "dns" && one.faults.length === 0 ? [t("dns.running")] : one.parts.map((part) => {
    const word = serviceParts[part]

    return word ? t(word) : part
  })

  return [place, parts.join(", ")].filter((piece) => piece !== "").join(" · ")
}

function serviceDown(one: ServiceHealth, t: Text, language: string): string {
  if (one.kind === "certificate") {
    return one.faults
      .map((fault) =>
        fault.code === "certificate-expired" && one.until !== null
          ? t("services.certificateExpired", { date: day(one.until, language) })
          : fault.code === "certificate-unreadable"
            ? serviceFault(fault, t)
            : upper(certificateWhy(fault.code, fault.detail, t, language) ?? serviceFault(fault, t)),
      )
      .join("; ")
  }

  return t("services.down", {
    time: moment(one.since, language),
    why: one.faults.map((fault) => certificateWhy(fault.code, fault.detail, t, language) ?? serviceFault(fault, t)).join("; "),
  })
}

// Opens a reason with a capital letter, as the lines of a certificate read.
function upper(text: string): string {
  return text.charAt(0).toUpperCase() + text.slice(1)
}

function needsModule(fault: ServiceFault): boolean {
  return fault.code === "interface-down" && fault.detail === "no-module"
}

function serviceFault(fault: ServiceFault, t: Text): string {
  if (fault.code === "proxy-fault") {
    const detail = fault.detail

    return detail.startsWith("proxy-certificate-") || detail === "proxy-tls-required" ? t(reason(detail)) : detail
  }

  if (needsModule(fault)) {
    return t("services.noModule")
  }

  const word = serviceFaults[fault.code]
  if (!word) {
    return fault.detail !== "" ? `${fault.code} (${fault.detail})` : fault.code
  }

  const text = t(word, { detail: fault.detail })

  return fault.detail !== "" && !text.includes(fault.detail) ? `${text} (${fault.detail})` : text
}

function serviceNote(note: ServiceFault, t: Text): string {
  if (note.code !== "certificate-expiring") {
    return serviceFault(note, t)
  }

  return note.detail === "0" ? t("services.certificateToday") : t("services.certificateExpiring", { days: note.detail })
}

function day(value: string, language: string): string {
  return new Date(value).toLocaleDateString(language)
}

function moment(value: string, language: string): string {
  const at = new Date(value)
  const clock = at.toLocaleTimeString(language, { hour: "2-digit", minute: "2-digit" })

  return at.toDateString() === new Date().toDateString() ? clock : `${at.toLocaleDateString(language)} ${clock}`
}
