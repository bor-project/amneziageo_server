import { useState } from "react"
import type { FormEvent } from "react"
import type { XrayFields } from "@/api/xrayInterfaces"
import { Line, Part } from "@/components/fields"
import { field, label, primary } from "@/components/styles"
import { useText } from "@/i18n"

export function XrayInterfaceForm({ start, hasKey, busy, onReview }: {
  start: XrayFields
  hasKey: boolean
  busy: boolean
  onReview: (fields: XrayFields) => void
}) {
  const t = useText()
  const [values, setValues] = useState(() => ({
    ...start,
    port: String(start.port),
    publishedPort: start.publishedPort === null ? "" : String(start.publishedPort),
    serverNames: formatList(start.serverNames),
    shortIds: formatList(start.shortIds),
    privateKey: "",
  }))

  function set(key: keyof typeof values, value: string) {
    setValues((current) => ({ ...current, [key]: value }))
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    if (busy) {
      return
    }

    onReview({
      ...values,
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
    <Part title="VLESS + XHTTP">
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
    </Part>
    <Part title="REALITY">
      <Line id="xray-reality-target" caption={t("xrayInterface.target")} value={values.target} onChange={(value) => set("target", value)} disabled={busy} />
      <Line id="xray-server-names" caption={t("xrayInterface.serverNames")} value={values.serverNames} onChange={(value) => set("serverNames", value)} disabled={busy} />
      <Line id="xray-short-ids" caption="Short IDs" value={values.shortIds} onChange={(value) => set("shortIds", value)} disabled={busy} />
      <Line id="xray-private-key" caption={t("xrayInterface.privateKey")} placeholder={hasKey ? t("xrayInterface.keyStored") : t("xrayInterface.generateKey")} password
        value={values.privateKey} onChange={(value) => set("privateKey", value)} disabled={busy} />
    </Part>
    <Part title={t("xrayInterface.publication")}>
      <Line id="xray-public-host" caption={t("xrayInterface.publicHost")} value={values.publishedHost} onChange={(value) => set("publishedHost", value)} disabled={busy} />
      <Line id="xray-public-port" caption={t("xrayInterface.publicPort")} value={values.publishedPort} onChange={(value) => set("publishedPort", value)} disabled={busy} />
    </Part>
    <div className="flex justify-end">
      <button type="submit" className={primary} disabled={busy}>{t("xrayInterface.preview")}</button>
    </div>
  </form>
}

function split(value: string) {
  return value.trim().split(/\s*,\s*|\s+/).filter(Boolean).map((part) => part === '""' ? "" : part)
}

function formatList(values: string[]) {
  return values.map((value) => value === "" ? '""' : value).join(", ")
}
