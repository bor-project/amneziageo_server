import { ProfileSettingsButton } from "@/components/ProfileSettingsButton"
import { useId, useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { Link } from "react-router-dom"
import { v4 } from "uuid"
import { client } from "@/api/client"
import { Dialog } from "@/components/Dialog"
import { Line, Pick } from "@/components/fields"
import { QrSheet } from "@/components/QrSheet"
import { RequestProblem } from "@/components/RequestProblem"
import { card, danger, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { draw } from "@/qr"
import { xrayLinkInfo, xraySubscriptions } from "@/components/xrayLinks"

interface Configuration {
  id: string
  clientId: string
  name: string
  subscriptionId: string
  subscription: string
  ready: boolean
  links: string[]
}

export function XrayConfigurations({ inbound }: { inbound: string }) {
  const t = useText()
  const cache = useQueryClient()
  const [name, setName] = useState("")
  const [subscription, setSubscription] = useState("")
  const [active, setActive] = useState("")
  const [id, setId] = useState(() => v4())
  const path = "/interfaces/xray/" + inbound + "/configurations"
  const queryKey = ["xray", "configurations", inbound]
  const configs = useQuery({
    queryKey,
    queryFn: async ({ signal }) => (await client.get<Configuration[]>(path, { signal })).data,
    retry: false,
    gcTime: 0,
  })
  const add = useMutation({
    mutationFn: async (draft: { id: string; name: string; subscriptionId?: string }) =>
      (await client.post<{ ready: boolean }>(path, draft, { timeout: 35000 })).data,
    onSettled: async () => { await cache.invalidateQueries({ queryKey: ["xray"] }) },
  })
  const all = configs.data ?? []
  const selected = all.find((item) => item.id === active)

  function create() {
    const given = subscription.trim()
    add.mutate({ id, name: name.trim(), subscriptionId: given || undefined }, {
      onSuccess: () => { setActive(id); setId(v4()); setName(""); setSubscription("") },
    })
  }

  return <section className={"space-y-4 p-4 " + card}>
    <h2 className="text-sm font-semibold text-ink">{t("tab.configs")}</h2>
    {configs.error && <RequestProblem error={configs.error} />}
    {add.error && <RequestProblem error={add.error} />}
    <form className="space-y-3" onSubmit={(event) => {
      event.preventDefault()
      if (name.trim() && !add.isPending) create()
    }}>
      <div className="grid gap-3 sm:grid-cols-2">
        <Line id="xray-client-name" caption={t("configs.name")} value={name} onChange={setName} disabled={add.isPending} />
        <Line id="xray-client-group" caption={t("xrayInterface.subscriptionId")} value={subscription} onChange={setSubscription}
          placeholder={t("xrayInterface.newSubscription")} disabled={add.isPending} password />
      </div>
      <button type="submit" className={primary} disabled={add.isPending || !name.trim()}>{t("xrayInterface.issue")}</button>
    </form>
    {all.length > 0 && <div>
      <label className={label} htmlFor="xray-configuration">{t("xrayInterface.issued")}</label>
      <select id="xray-configuration" className="mt-1 w-full rounded-lg border border-line-input bg-input px-3 py-2.25 text-sm"
        value={active} onChange={(event) => setActive(event.target.value)}>
        <option value="">{t("xrayInterface.chooseConfiguration")}</option>
        {all.map((config) => <option key={config.id} value={config.id}>{config.name}</option>)}
      </select>
    </div>}
    {selected && !selected.ready && <div className="flex flex-wrap items-center gap-2">
      <span>{t("xrayInterface.pending")}</span>
      <button type="button" className={secondary} disabled={add.isPending} onClick={() => add.mutate({
        id: selected.id, name: selected.name, subscriptionId: selected.subscriptionId,
      })}>{t("xrayInterface.retry")}</button>
    </div>}
    {selected && <Link className={secondary} to={"/clients/xray?id=" + selected.clientId}>{t("xrayClient.open")}</Link>}
    {selected?.ready && <Export key={selected.id} config={selected} refresh={() => cache.invalidateQueries({ queryKey: ["xray"] })} />}
  </section>
}

function Export({ config, refresh }: { config: Configuration; refresh: () => Promise<void> }) {
  const t = useText()
  const [subscription, setSubscription] = useState(config.subscriptionId)
  const update = useMutation({
    mutationFn: async () => client.put("/interfaces/xray/configurations/" + config.id + "/subscription", { subscriptionId: subscription.trim() }),
    onSuccess: refresh,
  })
  const [confirm, setConfirm] = useState(false)
  const remove = useMutation({
    mutationFn: async () => client.delete("/interfaces/xray/configurations/" + config.id),
    onSuccess: async () => { setConfirm(false); await refresh() },
  })
  return <>
    <form className="space-y-2" onSubmit={(event) => {
      event.preventDefault()
      if (!update.isPending && subscription.trim() !== config.subscriptionId) update.mutate()
    }}>
      <Line id="xray-config-subscription" caption={t("xrayInterface.subscriptionId")} value={subscription} onChange={setSubscription}
        password disabled={update.isPending} />
      {update.error && <RequestProblem error={update.error} />}
      <button type="submit" className={secondary} disabled={update.isPending || subscription.trim() === config.subscriptionId}>
        {t("clients.save")}
      </button>
    </form>
    <ProfileSettingsButton id={config.id} protocol="xray" name={config.name} />
    <button className={danger} type="button" onClick={() => setConfirm(true)}>{t("xrayInterface.revoke")}</button>
    {confirm && <Dialog title={t("xrayInterface.revoke")} onClose={() => { if (!remove.isPending) setConfirm(false) }}
      actions={<div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
        <button className={secondary} type="button" disabled={remove.isPending} onClick={() => setConfirm(false)}>{t("configs.cancel")}</button>
        <button className={danger} type="button" disabled={remove.isPending} onClick={() => remove.mutate()}>{t("xrayInterface.revoke")}</button>
      </div>}>
      <div>{config.name}</div>
      {remove.error && <RequestProblem error={remove.error} />}
    </Dialog>}
    {config.links.length === 0 && <RequestProblem word="xrayInterface.configurationUnavailable" />}
    <div className="grid gap-4 md:grid-cols-2">
      {config.links.map((link, index) => <XrayLinkQr key={link} value={link} index={index} />)}
      {config.subscription && <XraySubscription source={config.subscription} links={config.links} />}
    </div>
  </>
}

export function XrayLinkQr({ value, index }: { value: string; index: number }) {
  const t = useText()
  const { protocol, address } = xrayLinkInfo(value)
  const caption = [t("xrayClient.qr", { protocol }), address].filter(Boolean).join(" · ")
  return <XrayExportQr caption={caption} value={value} tail={"configuration-" + String(index + 1)} />
}

export function XraySubscription({ source, links }: { source: string; links: string[] }) {
  const t = useText()
  const id = useId()
  const [format, setFormat] = useState("xray")
  const choices = xraySubscriptions(source, links)
  const selected = choices.find((one) => one.format === format) ?? choices[0]
  return <div className="min-w-0 space-y-3">
    <Pick id={id} caption={t("xrayClient.format")} value={selected.format} onChange={setFormat}>
      {choices.map((one) => <option key={one.format} value={one.format}>{one.name}</option>)}
    </Pick>
    <XrayExportQr key={selected.url} caption={t("clients.qrSubscription") + " · " + selected.name} value={selected.url}
      tail={selected.format === "xray" ? "subscription" : "subscription-" + selected.format} />
  </div>
}

export function XrayExportQr({ caption, value, tail }: { caption: string; value: string; tail: string }) {
  const t = useText()
  const code = useQuery({ queryKey: ["xray", "qr", value], queryFn: () => draw(value), gcTime: 0 })
  return <QrSheet caption={caption} text={value} picture={code.data ?? null} name={"xray-" + tail + ".png"} plain={false} note={null} t={t} />
}
