import { useState } from "react"
import { stringifyXrayJson } from "@/api/xrayJson"
import { FieldError } from "@/components/FormValidation"
import { Line, ListLine, Multi, Pick } from "@/components/fields"
import { card, field, label, tool } from "@/components/styles"
import { useText } from "@/i18n"

const controls = {
  xhttpSettings: [
    ["xPaddingBytes", "text"],
    ["xPaddingObfsMode", "bool"],
    ["xPaddingPlacement", ["cookie", "header", "query", "queryInHeader"]],
    ["xPaddingMethod", ["repeat-x", "tokenish"]],
    ["xPaddingKey", "text"],
    ["xPaddingHeader", "text"],
    ["uplinkHTTPMethod", "text"],
    ["uplinkDataPlacement", ["auto", "body", "cookie", "header"]],
    ["uplinkChunkSize", "text"],
    ["uplinkDataKey", "text"],
    ["sessionIDPlacement", ["path", "cookie", "header", "query"]],
    ["sessionIDKey", "text"],
    ["sessionIDTable", "text"],
    ["sessionIDLength", "text"],
    ["seqPlacement", ["path", "cookie", "header", "query"]],
    ["seqKey", "text"],
    ["noGRPCHeader", "bool"],
    ["noSSEHeader", "bool"],
    ["scMaxBufferedPosts", "number"],
    ["serverMaxHeaderBytes", "number"],
    ["scMaxEachPostBytes", "text"],
    ["scMinPostsIntervalMs", "text"],
    ["scStreamUpServerSecs", "text"],
  ],
  xmux: [
    ["maxConcurrency", "text"],
    ["maxConnections", "text"],
    ["cMaxReuseTimes", "text"],
    ["hMaxRequestTimes", "text"],
    ["hMaxReusableSecs", "text"],
    ["hKeepAlivePeriod", "int64"],
  ],
  realitySettings: [
    ["show", "bool"],
    ["xver", ["0", "1", "2"]],
    ["minClientVer", "text"],
    ["maxClientVer", "text"],
    ["maxTimeDiff", "uint64"],
  ],
  fallback: [
    ["afterBytes", "uint64"],
    ["bytesPerSec", "uint64"],
    ["burstBytesPerSec", "uint64"],
  ],
  sniffing: [
    ["enabled", "bool"],
    ["metadataOnly", "bool"],
    ["routeOnly", "bool"],
    ["destOverride", "protocols"],
    ["domainsExcluded", "list"],
    ["ipsExcluded", "list"],
  ],
  sockopt: [
    ["tcpFastOpen", "fastOpen"],
    ["tcpKeepAliveInterval", "signed"],
    ["tcpKeepAliveIdle", "signed"],
    ["tcpWindowClamp", "signed"],
    ["tcpMaxSeg", "signed"],
    ["tcpUserTimeout", "signed"],
    ["acceptProxyProtocol", "bool"],
    ["tcpMptcp", "bool"],
    ["v6only", "bool"],
    ["tcpCongestion", "text"],
    ["interface", "text"],
    ["trustedXForwardedFor", "list"],
  ],
} as const

type Setting = (typeof controls)[keyof typeof controls][number]
type Block = "xhttpSettings" | "realitySettings" | "sniffing" | "sockopt"
type Values = Record<string, unknown>
const protocols = ["http", "tls", "https", "ssl", "quic", "fakedns", "fakedns+others"]

export function XrayAdvanced({ section, data, text, busy, onChange }: {
  section: Block
  data: Values | null
  text: string
  busy: boolean
  onChange: (value: string) => void
}) {
  const t = useText()
  const [json, setJson] = useState(false)
  const update = (value: Values) => onChange(stringifyXrayJson(value, 2))

  function nested(name: "xmux" | "limitFallbackUpload" | "limitFallbackDownload") {
    const saved = data?.[name]
    const values = saved && typeof saved === "object" ? saved as Values : {}
    return <details className="mt-4">
      <summary className="cursor-pointer text-sm font-medium">{t(`xrayOption.${name}`)}</summary>
      <Options name={name} settings={name === "xmux" ? controls.xmux : controls.fallback} values={values}
        onChange={(changes) => update({ ...data, [name]: Object.keys(changes).length ? changes : undefined })} />
    </details>
  }

  return <details className={`min-w-0 p-4.5 ${card}`}>
    <summary className="cursor-pointer text-sm font-semibold text-ink-soft">{t(`xrayOption.${section}`)}</summary>
    <fieldset disabled={busy} className="mt-3 min-w-0">
      <div className="flex items-center justify-between gap-2">
        <label className={label} htmlFor={json ? "xray-" + section : undefined}>{section}</label>
        <button type="button" className={tool} disabled={!data} onClick={() => setJson(!json)}>
          {json ? t("xrayInterface.form") : "JSON"}
        </button>
      </div>
      {json || !data ? <>
        <textarea id={"xray-" + section} rows={10} spellCheck={false} className={`mt-2 font-mono ${field}`}
          value={text} aria-invalid={!data} onChange={(event) => onChange(event.target.value)} />
        {!data && <FieldError>{t("xrayInterface.error.json")}</FieldError>}
      </> : <>
        <Options name={section} settings={controls[section]} values={data} onChange={update} />
        {section === "xhttpSettings" && nested("xmux")}
        {section === "realitySettings" && <>
          {nested("limitFallbackUpload")}
          {nested("limitFallbackDownload")}
        </>}
      </>}
    </fieldset>
  </details>
}

function Options({ name, settings, values, onChange }: {
  name: string
  settings: readonly Setting[]
  values: Values
  onChange: (value: Values) => void
}) {
  const t = useText()
  return <div className="mt-3 grid gap-3 sm:grid-cols-2">
    {settings.map(([key, kind]) => {
      const id = "xray-" + name + "-" + key
      const caption = t(`xrayOption.${key}`)
      const value = values[key]
      const text = String(value ?? "")
      const set = (next: unknown) => onChange({ ...values, [key]: next === "" ? undefined : next })
      if (kind === "protocols" || kind === "list") {
        const items = Array.isArray(value) ? value.filter((item) => typeof item === "string") : []
        if (kind === "list") return <ListLine key={key} id={id} caption={caption} value={items} onChange={set} />
        return <div key={key} className="min-w-0 sm:col-span-2">
          <label htmlFor={id} className={"mb-1 " + label}>{caption}</label>
          <Multi id={id} value={items} offers={protocols} placeholder={t("configs.default")} onChange={set} />
        </div>
      }
      if (kind === "bool") {
        return <Pick key={key} id={id} caption={caption} value={text}
          onChange={(choice) => set(choice === "" ? undefined : choice === "true")}>
          <option value="">{t("configs.default")}</option>
          <option value="true">{t("action.yes")}</option>
          <option value="false">{t("action.no")}</option>
        </Pick>
      }
      if (kind === "int64" || kind === "uint64") {
        return <div key={key}>
          <label className={label} htmlFor={id}>{caption}</label>
          <input id={id} className={"mt-1 " + field} value={text} placeholder={t("configs.default")}
            pattern={kind === "int64" ? "-?[0-9]+" : "[0-9]+"} maxLength={20}
            onChange={(event) => {
              const raw = event.target.value
              set(/^-?\d+$/.test(raw) ? BigInt(raw) : raw)
            }} />
        </div>
      }
      if (kind === "number" || kind === "signed") {
        return <div key={key}>
          <label className={label} htmlFor={id}>{caption}</label>
          <input id={id} className={"mt-1 " + field} type="number" step={1} placeholder={t("configs.default")}
            min={kind === "signed" ? -2147483648 : 0} max={kind === "signed" ? 2147483647 : Number.MAX_SAFE_INTEGER}
            value={text} onChange={(event) => set(event.target.value === "" ? undefined : Number(event.target.value))} />
        </div>
      }
      if (kind === "fastOpen") {
        return <Line key={key} id={id} caption={caption} value={text} placeholder="true / false / 0"
          onChange={(raw) => set(raw === "true" || raw === "false" ? raw === "true" : /^\d+$/.test(raw) ? Number(raw) : raw)} />
      }
      if (kind === "text") {
        return <Line key={key} id={id} caption={caption} value={text} placeholder={t("configs.default")} onChange={set} />
      }
      return <Pick key={key} id={id} caption={caption} value={text}
        onChange={(choice) => set(key === "xver" && choice ? Number(choice) : choice)}>
        <option value="">{t("configs.default")}</option>
        {kind.map((choice) => <option key={choice} value={choice}>{choice}</option>)}
      </Pick>
    })}
  </div>
}
