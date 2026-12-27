import { useState } from "react"
import { useNavigate } from "react-router-dom"
import { useQueryClient } from "@tanstack/react-query"
import { complaint } from "@/api/auth"
import { putXrayConnection, useDisconnectXray, useXraySettings, useXrayStatus } from "@/api/xray"
import type { XrayConnection, XrayStatus } from "@/api/xray"
import { EditorClose, useEditorExit } from "@/components/EditorExit"
import { ConfirmRemoval, FormFooter } from "@/components/FormFooter"
import { Line, Part, Switch } from "@/components/fields"
import { RequestProblem } from "@/components/RequestProblem"
import { primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

const operations: Record<keyof XrayStatus["capabilities"], TextKey> = {
  inbounds: "xray.inbounds",
  hosts: "xray.hosts",
  inboundClients: "xray.inboundClients",
  clientDirectory: "xray.clientDirectory",
  createInbounds: "xray.createInbounds",
  manageInbounds: "xray.manageInbounds",
  manageClients: "xray.manageClients",
  restartCore: "xray.restartCore",
  clientLinks: "xray.clientLinks",
  sharedRouting: "xray.sharedRouting",
}

const coreStates: Record<XrayStatus["coreState"], TextKey> = {
  running: "xray.running",
  stop: "xray.stopped",
  error: "xray.coreError",
  unknown: "xray.unknown",
}

export function XraySettings() {
  const settings = useXraySettings()

  const t = useText()
  if (settings.data === undefined) {
    return <div className="mt-4">{settings.error === null ? t("page.loading") : <RequestProblem error={settings.error} />}</div>
  }

  return <Editor key={settings.data.url} settings={settings.data} />
}

function Editor({ settings }: { settings: XrayConnection }) {
  const t = useText()
  const navigate = useNavigate()
  const cache = useQueryClient()
  const [address, setAddress] = useState(settings.url ?? "")
  const [token, setToken] = useState("")
  const [sharedNetwork, setSharedNetwork] = useState(settings.sharedNetwork)
  const [saving, setSaving] = useState(false)
  const [problem, setProblem] = useState<TextKey | null>(null)
  const disconnect = useDisconnectXray()
  const status = useXrayStatus(settings.hasToken)
  const pending = saving || disconnect.isPending
  const dirty = address.trim() !== (settings.url ?? "") || token.length > 0 || sharedNetwork !== settings.sharedNetwork
  const needsToken = !settings.hasToken || address.trim() !== settings.url
  const { prompt } = useEditorExit(dirty, pending)

  async function save() {
    setSaving(true)
    setProblem(null)
    try {
      const connected = await putXrayConnection(address.trim(), token, sharedNetwork)
      setToken("")
      await cache.cancelQueries({ queryKey: ["xray", "status"] })
      cache.setQueryData(["xray", "status"], connected.data)
      await Promise.all([
        cache.invalidateQueries({ queryKey: ["xray", "settings"] }),
        cache.invalidateQueries({ queryKey: ["xray", "interfaces"] }),
        cache.invalidateQueries({ queryKey: ["components"] }),
      ])
    } catch (error) {
      setProblem(complaint(error))
    } finally {
      setSaving(false)
    }
  }

  return <div className="mt-4 flex flex-col gap-4">
    <EditorClose onClose={() => navigate("/settings")} pending={pending} />
    {prompt}
    <form className="flex flex-col gap-4" onSubmit={(event) => {
      event.preventDefault()
      if (dirty && !pending && address.trim().length > 0 && (!needsToken || token.length > 0)) {
        void save()
      }
    }}>
      <Part title={t("xray.connection")}>
        <Line id="xray-url" caption={t("xray.url")} value={address} onChange={setAddress} wide disabled={pending} />
        <Line id="xray-token" caption={t("xray.token")} value={token} onChange={setToken}
          placeholder={settings.hasToken && !needsToken ? t("xray.tokenSaved") : ""}
          password wide disabled={pending} />
        <Switch id="xray-shared-network" caption={t("xrayRouting.sharedNetwork")} value={sharedNetwork}
          onChange={setSharedNetwork} disabled={pending} />
      </Part>
      {settings.hasToken && <Part title={t("xray.status")}>
        {status.error !== null && <div role="alert" className="text-alarm sm:col-span-2"><RequestProblem error={status.error} /></div>}
        {status.isFetching && status.data === undefined && <span>{t("page.loading")}</span>}
        {status.data !== undefined && status.error === null && <Status data={status.data} />}
      </Part>}
      <FormFooter word={problem} busy={pending} removeLabel="xray.disconnect"
        removal={settings.hasToken ? ({ cancel }) => <ConfirmRemoval title={t("xray.disconnectQuestion")}
          mutation={disconnect} target={null} onCancel={cancel} /> : undefined}>
        {settings.hasToken && <button type="button" className={secondary}
          disabled={pending || status.isFetching} onClick={() => { void status.refetch() }}>{t("xray.check")}</button>}
        <button type="submit" className={primary}
          disabled={!dirty || pending || address.trim().length === 0 || (needsToken && token.length === 0)}>{t("xray.save")}</button>
      </FormFooter>
    </form>
  </div>
}

function Status({ data }: { data: XrayStatus }) {
  const t = useText()
  return <>
    <dl className="grid content-start gap-1 text-sm">
      <div className="flex gap-2"><dt className="text-muted">3X-UI</dt><dd>{data.panelVersion}</dd></div>
      <div className="flex gap-2"><dt className="text-muted">Xray</dt><dd>{data.coreVersion || "—"}</dd></div>
      <div className="flex gap-2"><dt className="text-muted">{t("xray.core")}</dt><dd>{t(coreStates[data.coreState])}</dd></div>
    </dl>
    <dl className="grid content-start gap-1 text-sm">
      {(Object.keys(operations) as (keyof typeof operations)[]).map((operation) => (
        <div key={operation} className="flex justify-between gap-2">
          <dt className="text-muted">{t(operations[operation])}</dt>
          <dd>{t(data.capabilities[operation] ? "xray.allowed" : "xray.denied")}</dd>
        </div>
      ))}
    </dl>
  </>
}
