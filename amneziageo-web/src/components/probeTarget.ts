export const probeTypes = ["dns", "tcp", "http", "https"] as const
export type ProbeType = typeof probeTypes[number]

export function probeLabel(type: ProbeType, xray: boolean, t: (key: "outbounds.tcpGreeting") => string) {
  if (type === "tcp" && xray) return t("outbounds.tcpGreeting")
  return type === "dns" ? "DNS (UDP)" : type.toUpperCase()
}

export function parseProbe(value: string) {
  const match = /^(tcp|https?):\/\//i.exec(value.trimStart())
  const type = (match?.[1].toLowerCase() ?? "dns") as ProbeType
  return { type, target: match ? value.trimStart().slice(match[0].length) : value }
}

export function probeValue(type: ProbeType, target: string) {
  const pasted = parseProbe(target)
  if (pasted.type !== "dns") return pasted.type + "://" + pasted.target
  return type === "dns" ? target : type + "://" + target.trimStart()
}

export function switchProbe(value: string, type: ProbeType) {
  const { target } = parseProbe(value)
  const [authority, ...path] = target.trim().split("/")
  const host = !authority.startsWith("[") && authority.split(":").length > 2
    ? "[" + authority + "]" : authority
  if (type === "dns" || type === "tcp") return probeValue(type, host)
  return probeValue(type, [host, ...path].join("/"))
}
