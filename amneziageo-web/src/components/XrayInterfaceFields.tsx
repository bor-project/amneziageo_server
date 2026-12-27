import { useEffect, useState } from "react"
import type { FormEvent } from "react"
import type { XrayFields } from "@/api/xrayInterfaces"
import { parseXrayJson, stringifyXrayJson } from "@/api/xrayJson"
import { Line, Part, Pick, Switch } from "@/components/fields"
import { field, label, primary } from "@/components/styles"
import { XrayAdvanced } from "@/components/XrayAdvanced"
import { XrayVariants } from "@/components/XrayVariants"
import { useText } from "@/i18n"

const sections = ["xhttpSettings", "realitySettings", "sniffing", "sockopt"] as const
type Section = typeof sections[number]

function parseSettings(text: string): Record<string, unknown> | null {
  if (!text.trim()) return {}
  try {
    const parsed: unknown = parseXrayJson(text)
    if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) return parsed as Record<string, unknown>
  } catch {
    return null
  }
  return null
}

export function XrayInterfaceForm({ start, hasKey, busy, onReview, onDirty }: {
  start: XrayFields
  hasKey: boolean
  busy: boolean
  onReview: (fields: XrayFields) => void
  onDirty: (dirty: boolean) => void
}) {
  const t = useText()
  const [submitted, setSubmitted] = useState(false)
  const [advanced, setAdvanced] = useState<Partial<Record<Section, string>>>({})
  const [variants, setVariants] = useState(start.publishedVariants)
  const [initial] = useState(() => ({
    name: start.name,
    protocol: start.protocol || "vless",
    transport: start.transport || "xhttp",
    security: start.security || "reality",
    flow: start.flow ?? "",
    listen: start.listen,
    host: start.host,
    path: start.path,
    mode: start.mode,
    target: start.target,
    publishedHost: start.publishedHost,
    port: String(start.port),
    publishedPort: String(start.publishedPort ?? ""),
    serverNames: formatList(start.serverNames),
    shortIds: formatList(start.shortIds),
    subSortIndex: start.subSortIndex ?? 0,
    excludeFromSubscription: start.excludeFromSubscription ?? false,
    privateKey: "",
  }))
  const [values, setValues] = useState(initial)
  const xhttp = values.transport === "xhttp"
  const vision = values.transport === "tcp" && values.protocol === "vless"
  const visible = sections.filter((key) => xhttp || key !== "xhttpSettings")
  const dirty = variants !== start.publishedVariants
    || Object.entries(initial).some(([key, value]) => value !== values[key as keyof typeof values])
    || sections.some((key) => advanced[key] !== undefined && advanced[key] !== stringifyXrayJson(start[key] ?? {}, 2))
  useEffect(() => onDirty(dirty), [dirty, onDirty])

  function set<K extends keyof typeof values>(key: K, value: typeof values[K]) {
    setValues((current) => ({ ...current, [key]: value }))
  }

  const parsed: Pick<XrayFields, Section> = {}
  for (const key of sections) {
    const text = advanced[key]
    if (text !== undefined) parsed[key] = parseSettings(text)
  }
  const invalid = visible.some((key) => parsed[key] === null)

  function submit(event: FormEvent) {
    event.preventDefault()
    setSubmitted(true)
    if (busy || invalid || !values.publishedHost.trim()) {
      return
    }

    onReview({
      ...values,
      ...parsed,
      flow: vision ? values.flow : "",
      xhttpSettings: parsed.xhttpSettings ?? undefined,
      publishedHost: values.publishedHost.trim(),
      publishedVariants: variants !== start.publishedVariants ? variants : undefined,
      subSortIndex: values.subSortIndex !== (start.subSortIndex ?? 0) ? values.subSortIndex : undefined,
      excludeFromSubscription: values.excludeFromSubscription !== (start.excludeFromSubscription ?? false)
        ? values.excludeFromSubscription : undefined,
      port: Number(values.port),
      publishedPort: values.publishedPort.trim() === "" ? null : Number(values.publishedPort),
      serverNames: split(values.serverNames),
      shortIds: split(values.shortIds),
      privateKey: values.privateKey.trim() || null,
    })
  }

  return <form className="space-y-4" onSubmit={submit}>
    <Part title={t("xrayInterface.listener")}>
      <Line id="xray-name" caption={t("configs.name")} wide value={values.name} onChange={(value) => set("name", value)} disabled={busy} />
      <Line id="xray-listen" caption={t("xrayInterface.listen")} value={values.listen} onChange={(value) => set("listen", value)} placeholder={t("xrayInterface.allAddresses")} disabled={busy} />
      <Line id="xray-listen-port" caption={t("xrayInterface.listenPort")} value={values.port} onChange={(value) => set("port", value)} disabled={busy} />
    </Part>
    <Part title={t("xrayInterface.connection")}>
      <Pick id="xray-protocol" caption={t("xrayInterface.protocol")} value={values.protocol}
        onChange={(value) => set("protocol", value)} disabled={busy}>
        <option value="vless">VLESS</option>
        <option value="vmess">VMess</option>
        <option value="trojan">Trojan</option>
      </Pick>
      <Pick id="xray-transport" caption={t("xrayInterface.transport")} value={values.transport}
        onChange={(value) => set("transport", value)} disabled={busy}>
        <option value="xhttp">XHTTP</option>
        <option value="tcp">TCP</option>
      </Pick>
      <Pick id="xray-security" caption={t("xrayInterface.security")} value={values.security}
        onChange={(value) => set("security", value)} disabled={busy}>
        <option value="reality">REALITY</option>
      </Pick>
      {vision && <Pick id="xray-flow" caption="Flow" value={values.flow} onChange={(value) => set("flow", value)} disabled={busy}>
        <option value="">{t("xrayInterface.noFlow")}</option>
        <option value="xtls-rprx-vision">xtls-rprx-vision</option>
      </Pick>}
    </Part>
    {xhttp && <Part title="XHTTP">
      <Line id="xray-http-host" caption="Host" value={values.host} onChange={(value) => set("host", value)} disabled={busy} />
      <Line id="xray-http-path" caption={t("xrayInterface.path")} value={values.path} onChange={(value) => set("path", value)} disabled={busy} />
      <div>
        <label className={label} htmlFor="xray-mode">{t("xrayInterface.mode")}</label>
        <select id="xray-mode" className={"mt-1 " + field} value={values.mode} onChange={(event) => set("mode", event.target.value)} disabled={busy}>
          <option value="auto">auto</option>
          <option value="packet-up">packet-up</option>
          <option value="stream-up">stream-up</option>
          <option value="stream-one">stream-one</option>
        </select>
      </div>
    </Part>}
    <Part title="REALITY">
      <Line id="xray-reality-target" caption={t("xrayInterface.target")} value={values.target} onChange={(value) => set("target", value)} disabled={busy} />
      <Line id="xray-server-names" caption={t("xrayInterface.serverNames")} value={values.serverNames} onChange={(value) => set("serverNames", value)} disabled={busy} />
      <Line id="xray-short-ids" caption="Short IDs" value={values.shortIds} onChange={(value) => set("shortIds", value)} disabled={busy} />
      <Line id="xray-private-key" caption={t("xrayInterface.privateKey")} placeholder={hasKey ? t("xrayInterface.keyStored") : t("xrayInterface.generateKey")} password
        value={values.privateKey} onChange={(value) => set("privateKey", value)} disabled={busy} />
    </Part>
    <Part title={t("xrayInterface.publication")}>
      <Line id="xray-public-host" caption={t("xrayInterface.publicHost")} value={values.publishedHost} onChange={(value) => set("publishedHost", value)} disabled={busy}
        fault={submitted && !values.publishedHost.trim() ? t("xrayInterface.error.host") : ""} />
      <Line id="xray-public-port" caption={t("xrayInterface.publicPort")} value={values.publishedPort} onChange={(value) => set("publishedPort", value)} disabled={busy} />
      <div>
        <label className={label} htmlFor="xray-order">{t("xrayInterface.subscriptionOrder")}</label>
        <input id="xray-order" type="number" min={0} max={2147483647} defaultValue={values.subSortIndex}
          className={"mt-1 " + field} disabled={busy} onChange={(event) => set("subSortIndex", Number(event.target.value))} />
      </div>
      <Switch id="xray-exclude" caption={t("xrayInterface.exclude")} value={values.excludeFromSubscription}
        onChange={(value) => set("excludeFromSubscription", value)} disabled={busy} />
    </Part>
    <XrayVariants groups={variants ?? []} host={values.publishedHost} port={values.publishedPort || values.port}
      onChange={setVariants} busy={busy} xhttp={xhttp} />
    {visible.map((key) => <XrayAdvanced key={key} section={key} busy={busy}
      text={advanced[key] ?? stringifyXrayJson(start[key] ?? {}, 2)}
      data={advanced[key] === undefined ? start[key] ?? {} : parsed[key] ?? null}
      onChange={(text) => setAdvanced((current) => ({ ...current, [key]: text }))} />)}
    <div className="flex justify-end">
      <button type="submit" className={primary} disabled={busy || invalid}>{t("xrayInterface.preview")}</button>
    </div>
  </form>
}

function split(value: string) {
  return value.trim().split(/\s*,\s*|\s+/).filter(Boolean).map((part) => part === '""' ? "" : part)
}

function formatList(values: string[]) {
  return values.map((value) => value === "" ? '""' : value).join(", ")
}
