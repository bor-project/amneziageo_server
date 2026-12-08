import type { DiscoveredProxy, Outbound } from "@/api/outbounds"
import { Pick } from "@/components/fields"
import { useText } from "@/i18n"

const transportNames: Record<string, string> = { websocket: "WebSocket", http: "HTTP", xhttp: "XHTTP", quic: "QUIC" }

export function proxyLabel(proxy: DiscoveredProxy) {
  const host = proxy.host.includes(":") ? `[${proxy.host}]` : proxy.host
  return `${proxy.name} · ${transportNames[proxy.transport] ?? proxy.transport} · ${host}:${proxy.port}${proxy.path ? "/" + proxy.path : ""}`
}

export function LinkedProxy({ outbound, value, onChange }: {
  outbound: Outbound
  value?: string | null
  onChange: (value: string | null) => void
}) {
  const t = useText()
  const inherited = "inherit"
  const current = value ?? inherited
  const active = outbound.discovery?.active ?? (outbound.kind === "ws" ? "configured" : "")
  const offers = (outbound.discovery?.offers ?? []).filter((one) => one.compatible)
  const chosen = offers.find((one) => one.id === active)
  const inheritedLabel = active === "" ? t("outbounds.noProxy")
    : active === "configured" ? t("outbounds.configuredProxy") : chosen?.name ?? t("error.outboundProxyUnavailable")
  const gone = value != null && value !== "" && value !== "configured" && !offers.some((one) => one.id === value)
  if (outbound.kind === "local" || (offers.length === 0 && active === "" && value == null && outbound.kind !== "ws")) { return null }

  return <Pick id={`linked-proxy-${outbound.id}`} caption={t("outbounds.activeProxy")} value={current}
    onChange={(next) => onChange(next === inherited ? null : next)}>
    <option value={inherited}>{t("outbounds.sharedPath", { path: inheritedLabel })}</option>
    <option value="">{t("outbounds.noProxy")}</option>
    {outbound.kind === "ws" && <option value="configured">{t("outbounds.configuredProxy")}</option>}
    {offers.map((one) => <option key={one.id} value={one.id}>{proxyLabel(one)}</option>)}
    {gone && <option value={current} disabled>{t("error.outboundProxyUnavailable")}</option>}
  </Pick>
}
