import { useEffect, useState } from "react"
import { Link } from "react-router-dom"
import type { Endpoint, Owner } from "@/api/personal"
import { usePersonalTraffic } from "@/api/personalTraffic"
import type { LegacyXray, TrafficRow } from "@/api/personalTraffic"
import { EndpointLabel, Protocol } from "@/components/PersonalParts"
import { CurrentLimits, LimitsDialog } from "@/components/PersonalTrafficLimits"
import type { EditLimits, TrafficDraft } from "@/components/PersonalTrafficLimits"
import { RequestProblem } from "@/components/RequestProblem"
import { HeadActions } from "@/components/Section"
import { targetKey } from "@/components/personal"
import { historyRange, profileTarget, targetTotals, trafficGroups, utcDay } from "@/components/personalTraffic"
import type { Grouping, HistoryPeriod } from "@/components/personalTraffic"
import { card, field, label, tool } from "@/components/styles"
import { bytes } from "@/format"
import { useLanguage, useText } from "@/i18n"

const section = `${card} divide-y divide-line overflow-hidden text-sm`

function useToday() {
  const [day, setDay] = useState(() => utcDay(new Date()))
  useEffect(() => {
    const next = new Date(day).getTime() + 86_400_000
    const id = window.setTimeout(() => setDay(utcDay(new Date())), Math.max(0, next - Date.now()))
    return () => window.clearTimeout(id)
  }, [day])
  return day
}

export function OwnerTraffic({ owner, interfaces, may }: {
  owner: Owner; interfaces: Endpoint[]; may: boolean
}) {
  const t = useText()
  const today = useToday()
  const [period, setPeriod] = useState<HistoryPeriod>("month")
  const [from, setFrom] = useState(() => today.slice(0, 7) + "-01")
  const [to, setTo] = useState(today)
  const [grouping, setGrouping] = useState<Grouping>("devices")
  const [draft, setDraft] = useState<TrafficDraft | null>(null)
  const range = historyRange(period, today, from, to)
  const query = usePersonalTraffic(owner.id, range)
  const current = draft && query.data?.rows.find((row) => row.scope === draft.row.scope && row.id === draft.row.id)

  return <>
    <HeadActions>
      <button type="button" className={tool} disabled={!range || query.isFetching} onClick={() => void query.refetch()}>
        {t("xrayClient.refresh")}
      </button>
    </HeadActions>
    <Link to={`/clients/personal/${owner.id}`} className="inline-block text-sm wrap-anywhere text-brand-ink hover:underline">
      ‹ {owner.name}
    </Link>
    <div className="grid gap-3 sm:grid-cols-2">
      <label className={label}>{t("traffic.history")}
        <select className={`mt-1 ${field}`} value={period} onChange={(event) => setPeriod(event.target.value as HistoryPeriod)}>
          {(["day", "week", "month", "custom", "all"] as const).map((value) =>
            <option key={value} value={value}>{t(`traffic.${value}`)}</option>)}
        </select>
      </label>
      <label className={label}>{t("traffic.grouping")}
        <select className={`mt-1 ${field}`} value={grouping} onChange={(event) => setGrouping(event.target.value as Grouping)}>
          <option value="devices">{t("traffic.devices")}</option>
          <option value="targets">{t("traffic.targets")}</option>
        </select>
      </label>
      {period === "custom" && <>
        <label className={label}>{t("traffic.from")}
          <input type="date" className={`mt-1 min-w-0 ${field}`} value={from} max={to}
            aria-invalid={!range} onChange={(event) => setFrom(event.target.value)} />
        </label>
        <label className={label}>{t("traffic.to")}
          <input type="date" className={`mt-1 min-w-0 ${field}`} value={to} min={from}
            aria-invalid={!range} onChange={(event) => setTo(event.target.value)} />
        </label>
      </>}
    </div>
    {!range ? <p role="alert" className="text-sm text-alarm">{t("traffic.invalidRange")}</p>
      : query.isPending && <p role="status" className="text-sm text-muted">{t("page.loading")}</p>}
    {query.error && <div role="alert" className="text-sm text-alarm"><RequestProblem error={query.error} /></div>}
    {query.data && <TrafficBreakdown grouping={grouping} rows={query.data.rows} legacyXray={query.data.legacyXray}
      interfaces={interfaces} edit={may ? setDraft : undefined} />}
    {may && draft && <LimitsDialog ownerId={owner.id} current={current ?? undefined} draft={draft} close={() => setDraft(null)} />}
  </>
}

export function TrafficBreakdown({ grouping, rows, legacyXray, interfaces, edit }: {
  grouping: Grouping; rows: TrafficRow[]; legacyXray?: LegacyXray[]; interfaces: Endpoint[]; edit?: EditLimits
}) {
  const t = useText()
  const owner = rows.find((one) => one.scope === "owner")
  const devices = new Map(rows.filter((one) => one.scope === "device").map((one) => [one.id, one.name]))
  const endpoints = new Map(interfaces.map((item) => [targetKey(item), item]))
  const groups = trafficGroups(rows, grouping)

  return <>
    {owner && <section className={section}>
      <Usage row={owner} name={owner.name} edit={edit} />
    </section>}
    {groups.map(({ key, target, device, profiles }) => {
      const endpoint = target && endpoints.get(targetKey(target))
      const first = profiles[0]
      return <section key={key} className={section}>
        <div className="bg-hover">
          {device ? <Usage row={device} name={device.name} edit={edit} />
            : <div className="space-y-2 px-4 py-3">
              <h2 className="flex items-center gap-2 font-semibold wrap-anywhere">
                {endpoint ? <EndpointLabel item={endpoint} /> : grouping === "devices"
                  ? first.deviceId || t("clientInfo.unavailable") : first.name}
                {target && <Protocol protocol={target.protocol} />}
              </h2>
              <Volumes {...targetTotals(profiles)} />
            </div>}
        </div>
        {profiles.map((profile) => {
          const item = profileTarget(profile)
          const profileEndpoint = item && endpoints.get(targetKey(item))
          const deviceName = devices.get(profile.deviceId ?? "") ?? profile.deviceId ?? t("clientInfo.unavailable")
          const profileName = profile.name || profileEndpoint?.name || profile.id
          return <Usage key={profile.id} row={profile} edit={edit}
            name={grouping === "devices" ? profileName : deviceName}
            context={[deviceName, profileEndpoint?.server, profileName].filter(Boolean).join(" / ")}
            detail={grouping === "devices" ? profileEndpoint?.server : profileName} />
        })}
      </section>
    })}
    {!!legacyXray?.length && <section className={section}>
      <h2 className="bg-hover px-4 py-3 font-semibold">{t("traffic.legacyXray")}</h2>
      {legacyXray.map((account, index) => <div key={index} className="space-y-2 px-4 py-3">
        <h3 className="font-medium wrap-anywhere">{account.name}</h3>
        <Volumes uploadBytes={account.uploadBytes} downloadBytes={account.downloadBytes} missing={false} />
      </div>)}
    </section>}
    {!groups.length && <div className={`${card} p-4 text-sm text-muted`}>
      {t(grouping === "devices" ? "personal.noDevices" : "personal.noProfiles")}
    </div>}
  </>
}

function Usage({ row, name, detail, context, edit }: {
  row: TrafficRow; name: string; detail?: string; context?: string; edit?: EditLimits
}) {
  const t = useText()
  const language = useLanguage()
  const Heading = row.scope === "profile" ? "h3" : "h2"
  const title = row.scope === "profile" ? name : t(`traffic.${row.scope}`, { name })
  return <div className="space-y-2 px-4 py-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <Heading className="flex min-w-0 flex-wrap items-center gap-2 wrap-anywhere">
        <span className={row.scope === "profile" ? "font-medium" : "font-semibold"}>{title}</span>
        {row.protocol && <Protocol protocol={row.protocol} />}
        {detail && <span className="text-xs text-muted">{detail}</span>}
      </Heading>
      {row.updatedUtc && <time className="text-xs text-muted" dateTime={row.updatedUtc}>
        {t("traffic.updated")} · {new Date(row.updatedUtc).toLocaleString(language, { timeZone: "UTC" })} UTC
      </time>}
    </div>
    <Volumes downloadBytes={row.downloadBytes} uploadBytes={row.uploadBytes}
      missing={row.error === "unavailable" && !row.updatedUtc} />
    <CurrentLimits row={row} label={context ?? title} edit={edit} />
    {row.error && <p className="text-xs text-warn">
      {t(row.error === "unavailable" ? "traffic.unavailable" : "traffic.applyError")}
    </p>}
  </div>
}

function Volumes({ downloadBytes, uploadBytes, missing }: {
  downloadBytes: number; uploadBytes: number; missing: boolean
}) {
  const t = useText()
  if (missing && !downloadBytes && !uploadBytes) return <p className="text-sm text-muted">{t("clientInfo.unavailable")}</p>
  return <dl className="grid grid-cols-3 gap-x-2 gap-y-1 tabular-nums">
    {(["total", "download", "upload"] as const).map((key) => (
      <div key={key} className="min-w-0 wrap-anywhere">
        <dt className="text-xs text-muted">{t(`traffic.${key}`)}</dt>
        <dd className={key === "total" ? "font-semibold text-ink" : "text-body"}>
          {bytes(t, key === "total" ? downloadBytes + uploadBytes : key === "download" ? downloadBytes : uploadBytes)}
        </dd>
      </div>
    ))}
  </dl>
}
