import { useState } from "react"
import { useNavigate } from "react-router-dom"
import { useOutbounds, useProbeOutbound, useSaveXrayOutbound } from "@/api/outbounds"
import type { Outbound } from "@/api/outbounds"
import { useTail } from "@/components/crumbs"
import { EditorClose, useEditorExit } from "@/components/EditorExit"
import { ProbeFields } from "@/components/ProbeFields"
import { Line, ListLine, Part, Switch } from "@/components/fields"
import { FormFooter } from "@/components/FormFooter"
import { RequestProblem } from "@/components/RequestProblem"
import { ChannelState } from "@/components/RouteStates"
import { card, primary, secondary } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { OutboundRemove } from "@/pages/OutboundRemove"

export function XrayOutboundForm({ held, peer }: { held?: Outbound; peer: string | null }) {
  const t = useText()
  const language = useLanguage()
  const navigate = useNavigate()
  const connections = useOutbounds()
  const save = useSaveXrayOutbound()
  const probe = useProbeOutbound()
  const back = "/routing/channels"
  const [name, setName] = useState(held?.name ?? "")
  const [link, setLink] = useState("")
  const [target, setTarget] = useState(held?.probe ?? "")
  const [every, setEvery] = useState(held?.probeEvery ?? 30)
  const [dns, setDns] = useState(held?.dns ?? [])
  const [enabled, setEnabled] = useState(held?.isEnabled ?? true)
  const [closePrivate, setClosePrivate] = useState(held?.closePrivate ?? true)
  const [saved, setSaved] = useState(held)
  const detail = connections.data?.find((one) => one.id === saved?.id) ?? saved
  const busy = save.isPending || probe.isPending
  const dirty = name !== (saved?.name ?? "") || link !== "" || target !== (saved?.probe ?? "")
    || every !== (saved?.probeEvery ?? 30) || JSON.stringify(dns) !== JSON.stringify(saved?.dns ?? [])
    || enabled !== (saved?.isEnabled ?? true) || closePrivate !== (saved?.closePrivate ?? true)
  const { leave, prompt } = useEditorExit(dirty, busy)

  useTail([{ label: saved?.name ?? t("outbounds.addXray") }])

  return <form className="mt-4 flex min-w-0 flex-col gap-4" onSubmit={(event) => {
    event.preventDefault()
    if (busy || name.trim() === "" || saved === undefined && link.trim() === "") { return }
    save.mutate({ id: saved?.id, draft: { name, link, peer, probe: target, probeEvery: every, dns, isEnabled: enabled, closePrivate } }, {
      onSuccess: ({ data }) => {
        setLink("")
        setName(data.name)
        setTarget(data.probe)
        setEvery(data.probeEvery)
        setDns(data.dns ?? [])
        setSaved(data)
        if (held === undefined) {
          leave(() => navigate(`${back}/${data.id}/edit`, { replace: true }))
        }
      },
    })
  }}>
    <EditorClose onClose={() => navigate(back)} pending={busy} />
    <div className={card}>
      <Part title={t("outbounds.settings")}>
        <Line id="xray-outbound-name" caption={t("outbounds.name")} value={name} onChange={setName} disabled={busy} />
        <Line id="xray-outbound-link" caption={t(saved ? "outbounds.xrayReplace" : "outbounds.xrayLink")}
          value={link} onChange={setLink} wide password disabled={busy} />
        <Switch id="xray-outbound-enabled" caption={t("outbounds.enabled")} value={enabled} onChange={setEnabled} />
        <Switch id="xray-outbound-private" caption={t("outbounds.closePrivate")} value={closePrivate} onChange={setClosePrivate} />
      </Part>
      <Part title={t("tab.dns")}>
        <div className="sm:col-span-2"><ListLine id="xray-outbound-dns" caption={t("routing.serverDns")} value={dns} onChange={setDns} /></div>
      </Part>
      <Part title={t("outbounds.probe")}>
        <ProbeFields xray id="xray-outbound-probe" probe={target} every={every} onProbe={setTarget} onEvery={setEvery} disabled={busy} />
        {detail && <div className="sm:col-span-2 flex flex-wrap items-center justify-between gap-2">
          <ChannelState outbound={detail} t={t} language={language} />
          <button type="button" className={secondary} disabled={busy || !detail.isEnabled || target !== detail.probe || link !== ""}
            onClick={() => probe.mutate(detail.id)}>{t("outbounds.probeNow")}</button>
        </div>}
        {probe.error && <div role="alert" className="text-sm text-alarm"><RequestProblem error={probe.error} /></div>}
      </Part>
    </div>
    <FormFooter error={save.error} busy={busy} leave={leave}
      removal={detail ? (controls) => <OutboundRemove {...controls} held={detail} back={back} /> : undefined}>
      <button type="submit" className={primary}
        disabled={busy || !dirty || name.trim() === "" || saved === undefined && link.trim() === ""}>{t("xray.save")}</button>
    </FormFooter>
    {prompt}
  </form>
}
