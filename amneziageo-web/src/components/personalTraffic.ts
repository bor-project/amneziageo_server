import type { Target } from "@/api/personal"
import type { TrafficRange, TrafficRow } from "@/api/personalTraffic"
import type { TrafficPeriod } from "@/api/trafficLimits"

export type HistoryPeriod = TrafficPeriod | "custom" | "all"
export type Grouping = "devices" | "targets"

export function utcDay(now: Date) {
  return now.toISOString().slice(0, 10)
}

function validDay(day: string) {
  const date = new Date(day)
  return day >= "0001-01-01" && day <= "9999-12-31" && Number.isFinite(date.getTime()) && utcDay(date) === day
}

export function historyRange(period: HistoryPeriod, today: string, from: string, to: string): TrafficRange | null {
  if (period === "all") return {}
  if (period === "custom") {
    return validDay(from) && validDay(to) && from <= to ? { from, to } : null
  }
  const start = new Date(today)
  if (period === "week") start.setUTCDate(start.getUTCDate() - (start.getUTCDay() + 6) % 7)
  if (period === "month") start.setUTCDate(1)
  return { from: utcDay(start), to: today }
}

export function canWrite(row: TrafficRow, current: TrafficRow | undefined) {
  return row.editable && current?.editable === true && current.scope === row.scope && current.id === row.id &&
    current.stamp === row.stamp
}

export function profileTarget(row: TrafficRow): Target | null {
  const { protocol, serverId, interfaceId } = row
  return protocol && serverId && interfaceId ? { protocol, serverId, interfaceId } : null
}

interface TrafficGroup {
  key: string
  device?: TrafficRow
  target?: Target
  profiles: TrafficRow[]
}

export function trafficGroups(rows: TrafficRow[], grouping: Grouping) {
  const groups = new Map<string, TrafficGroup>()
  if (grouping === "devices") {
    for (const device of rows) {
      if (device.scope === "device") groups.set(device.id, { key: device.id, device, profiles: [] })
    }
  }
  for (const row of rows) {
    if (row.scope !== "profile") continue
    const target = grouping === "targets" ? profileTarget(row) : null
    const key = grouping === "devices" ? row.deviceId : target
      ? JSON.stringify([target.serverId, target.protocol, target.interfaceId]) : null
    const id = key ?? "missing:" + row.id
    const group = groups.get(id)
    if (group) group.profiles.push(row)
    else groups.set(id, { key: id, target: target ?? undefined, profiles: [row] })
  }
  return [...groups.values()]
}

export function targetTotals(profiles: TrafficRow[]) {
  let downloadBytes = 0
  let uploadBytes = 0
  for (const profile of profiles) {
    downloadBytes += profile.downloadBytes
    uploadBytes += profile.uploadBytes
  }
  const missing = profiles.every((one) => one.error === "unavailable" && !one.updatedUtc)
  return { downloadBytes, uploadBytes, missing }
}
