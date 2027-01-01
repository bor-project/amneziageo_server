function protocolName(protocol: string) {
  switch (protocol.toLowerCase()) {
    case "vless": return "VLESS"
    case "vmess": return "VMess"
    case "trojan": return "Trojan"
    default: return protocol
  }
}

export function xrayProfile(protocol: string | null, transport: string | null, security: string | null, flow?: string) {
  return [protocolName(protocol ?? ""), transport?.toUpperCase(), security?.toUpperCase(), flow].filter(Boolean).join(" + ") || "—"
}

export function xrayLinkInfo(value: string) {
  const scheme = value.split(":", 1)[0].toLowerCase()
  if (!["vmess", "vless", "trojan"].includes(scheme)) return { protocol: "Xray", address: "", transport: "" }
  const protocol = protocolName(scheme)
  const unknown = { protocol, address: "", transport: "" }
  try {
    if (scheme === "vmess") {
      const body = value.slice("vmess://".length).split(/[?#]/, 1)[0].replace(/-/g, "+").replace(/_/g, "/")
      const bytes = Uint8Array.from(atob(body), (char) => char.charCodeAt(0))
      const data = JSON.parse(new TextDecoder().decode(bytes))
      const transport = typeof data?.net === "string" ? data.net.toLowerCase() : ""
      const host = data?.add
      const port = Number(data?.port)
      if (typeof host !== "string" || !host || /[\s/@?#]/.test(host) || !Number.isInteger(port) || port < 1 || port > 65535) {
        return { ...unknown, transport }
      }
      const address = host.includes(":") && !host.startsWith("[") ? `[${host}]:${port}` : `${host}:${port}`
      return { protocol, address, transport }
    }
    const url = new URL(value)
    if (!url.username || !url.hostname) return unknown
    return { protocol, address: url.host, transport: url.searchParams.get("type")?.toLowerCase() ?? "tcp" }
  } catch {
    return unknown
  }
}

export function xraySubscriptions(source: string, links: string[] = []) {
  const choices = [{ format: "xray", name: "Xray", url: source }]
  if (!URL.canParse(source)) return choices
  const url = new URL(source)
  if (url.protocol !== "https:" && url.protocol !== "http:") return choices
  const clash = !links.some((link) => {
    const { protocol, transport } = xrayLinkInfo(link)
    return (protocol === "Trojan" || protocol === "VMess") && transport === "xhttp"
  })
  const formats = [["xray-plain", "Xray URI"], ["xray-json", "Xray JSON"]]
  if (url.protocol === "https:") formats.push(["happ", "Happ"], ["happ-json", "Happ JSON"])
  if (clash) formats.push(["mihomo", "Mihomo"], ["clash", "Clash Meta"])
  for (const [format, name] of formats) {
    url.searchParams.set("format", format)
    choices.push({ format, name, url: url.href })
  }
  return choices
}
