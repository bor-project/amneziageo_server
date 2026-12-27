import { useState } from "react"
import { v4 } from "uuid"
import type { XrayHostGroup, XrayHostOptions } from "@/api/xrayInterfaces"
import { Line, Switch } from "@/components/fields"
import { card, danger, field, label, secondary } from "@/components/styles"
import { parts } from "@/format"
import { useText } from "@/i18n"

const defaults: XrayHostOptions = {
  security: "same", sni: "", host: "", path: "", fingerprint: "", alpn: "", addressSni: false, emptySni: false,
}

function newVariant(): XrayHostGroup {
  return { id: v4(), addresses: [""], port: 0, disabled: false, hidden: false, sortOrder: 0, remark: "", options: null }
}

export function XrayVariants({ groups, onChange, busy, host, port, xhttp }: {
  groups: XrayHostGroup[]
  onChange: (value: XrayHostGroup[]) => void
  busy: boolean
  host: string
  port: string
  xhttp: boolean
}) {
  const t = useText()
  return <section className={`space-y-3 p-4.5 ${card}`}>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="text-sm font-semibold text-ink-soft">{t("xrayInterface.variants")}</h2>
      <button type="button" className={secondary} disabled={busy || groups.length >= 64}
        onClick={() => onChange([...groups, newVariant()])}>{t("action.add")}</button>
    </div>
    {groups.map((group) => <Variant key={group.id} group={group} busy={busy} host={host} port={port} xhttp={xhttp}
      change={(value) => onChange(groups.map((one) => one.id === group.id ? value : one))}
      remove={() => onChange(groups.filter((one) => one.id !== group.id))} />)}
  </section>
}

function Variant({ group, change, remove, busy, host, port, xhttp }: {
  group: XrayHostGroup
  change: (value: XrayHostGroup) => void
  remove: () => void
  busy: boolean
  host: string
  port: string
  xhttp: boolean
}) {
  const t = useText()
  const id = "xray-variant-" + group.id
  const options = group.options ?? defaults
  const [addresses, setAddresses] = useState(() => group.addresses.length === 1 ? group.addresses[0]
    : group.addresses.map((value) => value || '""').join(", "))
  const sniMode = options.addressSni ? "address" : options.emptySni ? "empty" : "name"

  function update(patch: Partial<XrayHostGroup>) {
    change({ ...group, ...patch })
  }

  function setOptions(patch: Partial<XrayHostOptions>) {
    update({ options: { ...options, ...patch } })
  }

  function setHosts(value: string) {
    setAddresses(value)
    const entries = parts(value).map((part) => part === '""' ? "" : part)
    update({ addresses: entries.length ? entries : [""] })
  }

  return <fieldset disabled={busy} className="grid min-w-0 gap-3 border-t border-line pt-3 sm:grid-cols-2">
    <Line id={id + "-remark"} caption={t("configs.name")} value={group.remark} onChange={(remark) => update({ remark })} />
    <div>
      <label className={label} htmlFor={id + "-order"}>{t("xrayInterface.order")}</label>
      <input id={id + "-order"} type="number" min={0} max={2147483647} defaultValue={group.sortOrder}
        className={"mt-1 " + field} onChange={(event) => update({ sortOrder: Number(event.target.value) })} />
    </div>
    <Line id={id + "-addresses"} caption={t("routing.addresses")} value={addresses} placeholder={host} onChange={setHosts} />
    <div>
      <label className={label} htmlFor={id + "-port"}>{t("xrayInterface.publicPort")}</label>
      <input id={id + "-port"} type="number" min={0} max={65535} defaultValue={group.port || ""} placeholder={port}
        className={"mt-1 " + field} onChange={(event) => update({ port: Number(event.target.value) })} />
    </div>
    <Switch id={id + "-enabled"} caption={t("configs.enabled")} value={!group.disabled} onChange={(on) => update({ disabled: !on })} />
    <Switch id={id + "-hidden"} caption={t("xrayInterface.hidden")} value={group.hidden} onChange={(hidden) => update({ hidden })} />
    <details className="min-w-0 sm:col-span-2">
      <summary className="cursor-pointer text-sm font-medium">{t("configs.advanced")}</summary>
      <div className="mt-3 grid gap-3 sm:grid-cols-2">
        <div>
          <label className={label} htmlFor={id + "-security"}>{t("xrayInterface.security")}</label>
          <select id={id + "-security"} className={"mt-1 " + field} value={options.security}
            onChange={(event) => setOptions({ security: event.target.value === "reality" ? "reality" : "same" })}>
            <option value="same">{t("configs.default")}</option>
            <option value="reality">REALITY</option>
          </select>
        </div>
        <Line id={id + "-fingerprint"} caption="Fingerprint" value={options.fingerprint} onChange={(fingerprint) => setOptions({ fingerprint })} />
        <div>
          <label className={label} htmlFor={id + "-sni-mode"}>SNI</label>
          <select id={id + "-sni-mode"} className={"mt-1 " + field} value={sniMode}
            onChange={(event) => setOptions({ addressSni: event.target.value === "address", emptySni: event.target.value === "empty" })}>
            <option value="name">{t("xrayInterface.serverName")}</option>
            <option value="address">{t("xrayInterface.publicHost")}</option>
            <option value="empty">{t("xrayInterface.noSni")}</option>
          </select>
        </div>
        <Line id={id + "-sni"} caption={t("xrayInterface.serverName")} value={options.sni} disabled={sniMode !== "name"}
          placeholder={t("configs.default")} onChange={(sni) => setOptions({ sni })} />
        {xhttp && <>
          <Line id={id + "-host"} caption="Host" value={options.host} onChange={(host) => setOptions({ host })} />
          <Line id={id + "-path"} caption={t("xrayInterface.path")} value={options.path} onChange={(path) => setOptions({ path })} />
        </>}
        <Line id={id + "-alpn"} caption="ALPN" value={options.alpn} onChange={(alpn) => setOptions({ alpn })} />
      </div>
    </details>
    <div className="sm:col-span-2">
      <button type="button" className={danger} onClick={remove}>{t("xrayInterface.removeVariant")}</button>
    </div>
  </fieldset>
}
