import { ValidationMessage } from "@/components/FormValidation"
import { ConfirmRemoval, FormFooter } from "@/components/FormFooter"
import type { RemovalControls } from "@/components/FormFooter"
import { useRef, useState } from "react"
import axios from "axios"
import { v4 as uuid } from "uuid"
import { Navigate, useNavigate, useParams } from "react-router-dom"
import { complaint } from "@/api/auth"
import { usePanel } from "@/api/panel"
import { useProxies, useProxyDraft, useRemoveProxy, useSaveProxy } from "@/api/proxies"
import type { ProxyDestination, ProxyDraft, ProxySaveDraft, TransportProxy } from "@/api/proxies"
import { AppSign } from "@/components/AppMark"
import { Count, Line, Part, Pick, Regenerate, Switch } from "@/components/fields"
import { pathFault, usePathHolders, useSocketHolders } from "@/components/ports"
import { proxyFaults } from "@/components/proxyValidation"
import { GrantedProxyTargets, ProxyTargetSources } from "@/components/ProxyTargetGrants"
import { groupProxyTargetGrants, proxyTargetKey } from "@/components/proxyTargetView"
import type { ProxyField } from "@/components/proxyValidation"
import { KeepQuestion } from "@/components/PortNote"
import { TokenSecret } from "@/components/TokenSecret"
import { useTail } from "@/components/crumbs"
import { EditorClose, useEditorExit, useEditorRevision } from "@/components/EditorExit"
import { field, label, note, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"
import { same } from "@/store/draftSlice"
import { useSpot } from "@/store/spots"
import { ProxyTokens } from "@/pages/ProxyTokenPage"

export function ProxyPage() {
  const { proxyId } = useParams()
  const all = useProxies()
  const fresh = useProxyDraft(proxyId === undefined)
  const [revision, restart] = useEditorRevision()
  const back = useSpot("/proxies")
  const held = proxyId === undefined ? fresh.data : all.data?.find((one) => one.id === Number(proxyId))
  const t = useText()
  useTail([{ label: (held?.displayName || held?.name) || t("proxies.new") }])
  if (held === undefined) {
    return all.isPending || fresh.isPending && proxyId === undefined ? <div className="mt-4 text-sm text-muted">{t("geo.loading")}</div> : <Navigate to={back} replace />
  }
  return <ProxyForm key={`${held.id}:${revision}`} start={held} restart={restart} />
}

function ProxyForm({ start, restart }: { start: TransportProxy; restart: () => void }) {
  const t = useText()
  const hint = (key: TextKey) => <div className={note}>{t(key)}</div>
  const navigate = useNavigate()
  const back = useSpot("/proxies")
  const save = useSaveProxy()
  const settings = usePanel().data
  const registered = useProxies().data ?? []
  const { udpTargetGrants = [], ...editable } = start
  const startingTargets = start.targets ?? { restricted: false, destinations: [] }
  const initial = { ...editable, transport: start.transport === "xhttp" && start.protocolVersion === 2 ? "http" as const : start.transport,
    useCertificate: start.useCertificate ?? true, allowAnonymous: start.allowAnonymous ?? false,
    targets: { ...startingTargets, destinations: startingTargets.destinations.map((one) =>
      one.allowAnonymous == null ? { host: one.host, port: one.port } : one) } }
  const [draft, setDraft] = useState<ProxyDraft>(initial)
  const [asking, setAsking] = useState(false)
  const [firstToken, setFirstToken] = useState("")
  const [issued, setIssued] = useState<{ proxyId: number; name: string; secret: string } | null>(null)
  const [uncertain, setUncertain] = useState(false)
  const createAttempt = useRef<ProxySaveDraft | null>(null)
  const submitting = useRef(false)
  const creating = start.id === 0
  const canIssue = creating && draft.hosted
  const tokenName = canIssue ? firstToken.trim() : ""
  const badTokenName = tokenName.length > 64 || /\p{Cc}/u.test(tokenName)
  const edited = !same(draft, initial) || tokenName.length > 0
  const { leave, prompt } = useEditorExit(issued === null && edited, save.isPending)
  const targets = draft.targets!
  const mode = targets.local ? "local" : targets.restricted ? "selected" : "any"
  const granted = groupProxyTargetGrants(udpTargetGrants)
  const manual = new Set(mode === "selected" ? targets.destinations.map(proxyTargetKey) : [])
  const inherited = [...granted].filter(([key]) => !manual.has(key)).map(([, target]) => target)
  const paths = [...usePathHolders({ proxy: start.id, config: start.legacyConfigId ?? undefined }), ...useSocketHolders({ config: start.legacyConfigId ?? undefined })]
  const listenPort = draft.listenPort || draft.port
  const path = pathFault(t, draft.path, listenPort, paths)
  const fields = proxyFaults(t, draft, start.id, registered, path)
  const valid = !badTokenName && Object.values(fields).every((one) => one.length === 0)
  const server = axios.isAxiosError(save.error) ? save.error.response?.data as { field?: ProxyField; entity?: string; reason?: string } | undefined : undefined
  function fault(field: ProxyField) {
    return fields[field] || (server?.field === field && server.reason === "udp-port-held-by-another-process" ? t("error.proxyPortHeld", { port: listenPort }) : "") || (server?.field === field ? server.entity ? t("error.pathTaken", { name: server.entity }) : t(complaint(save.error)) : "")
  }
  function put(change: Partial<ProxyDraft>) { save.reset(); setDraft({ ...draft, ...change }) }

  function destination(index: number, change: Partial<ProxyDestination>) {
    const destinations = targets.destinations.map((one, at) => {
      if (at !== index) { return one }
      const updated = { ...one, ...change }
      return proxyTargetKey(one) === proxyTargetKey(updated) ? updated : { ...updated, allowAnonymous: false }
    })
    put({ targets: { ...targets, destinations } })
  }

  function addDestination({ host = "", port = 51820 }: Partial<ProxyDestination> = {}) {
    put({ targets: { ...targets, destinations: [...targets.destinations, { host, port, allowAnonymous: false }] } })
  }

  async function send(keep?: boolean) {
    if (submitting.current) { return }
    setAsking(false)
    submitting.current = true
    let body: ProxySaveDraft = { ...draft, keep }
    if (creating) {
      body = createAttempt.current ?? {
        ...body,
        createRequestId: uuid(),
        initialTokenName: tokenName || undefined,
      }
      createAttempt.current = body
    }

    try {
      const result = await save.mutateAsync({ id: start.id, draft: body })
      createAttempt.current = null
      setUncertain(false)
      if (creating) {
        const { proxy, initialToken } = result
        save.reset()
        if (initialToken) {
          setIssued({ proxyId: proxy.id, name: initialToken.token.name, secret: initialToken.secret })
        } else {
          leave(() => navigate("/proxies/" + proxy.id + "/edit", { replace: true }))
        }
      } else {
        restart()
      }
    } catch (failure) {
      if (creating && axios.isAxiosError(failure)
        && (!failure.response || failure.response.status >= 500 || failure.response.status === 408 || failure.response.status === 429)) {
        setUncertain(true)
      } else {
        createAttempt.current = null
        setUncertain(false)
      }
    } finally {
      submitting.current = false
    }
  }
  function certificate(domain: string) {
    if (domain === "__own") { return }
    put(domain.length === 0 ? { certificate: "", certificateKey: "" } : {
      certificate: `${settings?.certificateRoot ?? "/etc/letsencrypt/live"}/${domain}/fullchain.pem`,
      certificateKey: `${settings?.certificateRoot ?? "/etc/letsencrypt/live"}/${domain}/privkey.pem`,
    })
  }
  const domain = draft.certificate.length === 0 ? "" : (settings?.certificates ?? []).find((name) => draft.certificate === `${settings?.certificateRoot}/${name}/fullchain.pem`) ?? "__own"
  if (issued !== null) {
    return <TokenSecret name={issued.name} secret={issued.secret} back={"/proxies/" + issued.proxyId + "/edit"} />
  }
  return <div className="mt-4 flex flex-col gap-4">
    <EditorClose onClose={() => navigate(back)} pending={save.isPending} />
    <fieldset disabled={save.isPending || uncertain} className="contents">
    <Part title={t("proxies.main")}>
      <div className="sm:col-span-2"><Switch id="proxy-enabled" caption={t("geo.enabled")} value={draft.isEnabled} onChange={(isEnabled) => put({ isEnabled })} />{hint("proxies.help.enabled")}</div>
      <Line id="proxy-name" preview={t("proxies.help.name")} caption={t("proxies.name")} value={draft.name} fault={fault("name")} onChange={(name) => put({ name })} />
      <Pick id="proxy-transport" note={hint("proxies.help.transport")} caption={t("proxies.transport")} value={draft.transport} onChange={(transport) => put({ transport: transport as ProxyDraft["transport"],
        protocolVersion: transport === "http" ? 2 : 0, httpMethod: "GET" })}>
        <option value="websocket">WebSocket</option><option value="http">HTTP</option><option value="quic">QUIC</option>
        {draft.transport === "xhttp" && <option value="xhttp">XHTTP</option>}
      </Pick>
      <div className="sm:col-span-2"><Switch id="proxy-hosted" caption={t("proxies.hosted")} value={draft.hosted} onChange={(hosted) => put({ hosted })} />{hint("proxies.help.hosted")}</div>
      <Line id="proxy-host" preview={t("proxies.help.host")} caption={t("proxies.host")} value={draft.host} fault={fault("host")} onChange={(host) => put({ host: host.trim() })} />
      <Count id="proxy-port" note={hint("proxies.help.port")} caption={t("proxies.port")} value={draft.port} fault={fault("port")} onChange={(port) => put({ port })} />
      <Count id="proxy-listen-port" note={hint("proxies.help.listenPort")} caption={t("proxies.listenPort")} value={draft.listenPort} unset={String(draft.port)} fault={fault("listenPort")} onChange={(listenPort) => put({ listenPort })} />
      {draft.transport === "http" && <>
        <Pick id="proxy-http-method" note={hint("proxies.help.httpMethod")} caption={<span className="flex items-center gap-1">{t("proxies.httpMethod")}{draft.httpMethod === "GET" && <AppSign className="size-3.5" />}</span>} value={draft.httpMethod} onChange={(httpMethod) => put({ httpMethod: httpMethod as "GET" | "POST" })}>
          <option value="GET">GET</option><option value="POST">POST</option>
        </Pick>
      </>}
      <Line id="proxy-path" preview={t("proxies.help.path")} caption={t("proxies.path")} value={draft.path} onChange={(value) => put({ path: value.trim().replace(/^\/+|\/+$/g, "") })} fault={fault("path")}
        after={<Regenerate title={t("proxies.generate")} onClick={() => put({ path: [...crypto.getRandomValues(new Uint8Array(8))].map((one) => one.toString(16).padStart(2, "0")).join("") })} />} />
      {fault("transport") && <div className="text-xs text-alarm sm:col-span-2"><ValidationMessage field>{fault("transport")}</ValidationMessage></div>}
    </Part>
    <Part title={t("proxies.access")}>
      <div><Switch id="proxy-opened" caption={t("proxies.openPort")} value={draft.opened} onChange={(opened) => put({ opened })} />{hint("proxies.help.opened")}</div>
      {mode !== "selected" && <div><Switch id="proxy-anonymous" caption={t("proxies.allowAnonymous")} value={draft.allowAnonymous} onChange={(allowAnonymous) => put({ allowAnonymous })} />{hint("proxies.help.anonymous")}</div>}
      {canIssue && <Line id="proxy-initial-token" wide caption={t("proxies.initialToken")}
        value={firstToken} fault={badTokenName ? t("error.badTokenName") : ""}
        onChange={(name) => { save.reset(); setFirstToken(name) }} />}
      {!draft.hosted && <div className="sm:col-span-2">
        <label htmlFor="upstream-proxy-credential" className={label}>{t("proxies.upstreamCredential")}</label>
        <input id="upstream-proxy-credential" type="password" autoComplete="new-password" className={field}
          value={draft.upstreamCredential ?? ""}
          placeholder={start.hasUpstreamCredential && draft.upstreamCredential === undefined ? t("outbounds.proxyTokenKept") : undefined}
          onChange={(event) => put({ upstreamCredential: event.target.value })} />
        {start.hasUpstreamCredential && draft.upstreamCredential === undefined && <button type="button"
          className={secondary} onClick={() => put({ upstreamCredential: "" })}>{t("proxies.clearUpstreamCredential")}</button>}
      </div>}
    </Part>
    {start.id > 0 && <ProxyTokens id={start.id} disabled={edited || save.isPending} />}
    <Part title={t("proxies.targets")}>
      <Pick id="proxy-target-mode" note={hint("proxies.help.targets")} caption={t("proxies.targetMode")} value={mode} onChange={(value) => put({ targets: { restricted: value !== "any", local: value === "local", destinations: value === "local" ? [] : targets.destinations } })}>
        <option value="local">{t("proxies.localTargets")}</option>
        <option value="selected">{t("proxies.selectedTargets")}</option>
        <option value="any">{t("proxies.anyTargets")}</option>
      </Pick>
      {mode === "selected" && targets.destinations.map((one, index) => <div key={index} className="grid grid-cols-[1fr_8rem_auto] items-start gap-2 sm:col-span-2">
        <Line preview={t("proxies.help.targetHost")} id={`proxy-target-host-${index}`} caption={t("proxies.targetHost")} value={one.host} onChange={(host) => destination(index, { host })} />
        <Count id={`proxy-target-port-${index}`} caption={t("proxies.port")} value={one.port} onChange={(port) => destination(index, { port })} />
        <button type="button" className={`mt-5 ${secondary}`} aria-label={t("geo.remove")} onClick={() => put({ targets: { ...targets, destinations: targets.destinations.filter((_, at) => at !== index) } })}>×</button>
        <div className="col-span-3 flex flex-wrap items-center justify-between gap-x-4 gap-y-2">
          <ProxyTargetSources manual sources={granted.get(proxyTargetKey(one))?.sources} />
          <Switch id={"proxy-target-anonymous-" + index} caption={t("proxies.targetAnonymous")}
            value={one.allowAnonymous ?? draft.allowAnonymous} onChange={(allowAnonymous) => destination(index, { allowAnonymous })} />
        </div>
      </div>)}
      {inherited.length > 0 && <div className="sm:col-span-2"><GrantedProxyTargets targets={inherited}
        onAddManual={mode === "selected" && targets.destinations.length < 64 ? addDestination : undefined} /></div>}
      {mode === "selected" && <div className="sm:col-span-2"><button type="button" className={secondary}
        disabled={targets.destinations.length >= 64} onClick={() => addDestination()}>{t("action.add")}</button></div>}
      {fault("targets") && <div className="text-xs text-alarm sm:col-span-2"><ValidationMessage field>{fault("targets")}</ValidationMessage></div>}
    </Part>
    <Part title={t("settings.partCertificate")}>
      {(!draft.useCertificate || draft.originHttp) && <div className="sm:col-span-2"><button type="button" className={secondary} onClick={() => put({ useCertificate: true, originHttp: false })}>{t("proxies.enableTls")}</button></div>}
      <Pick id="proxy-certificate-domain" note={hint("proxies.help.domain")} caption={t("settings.domain")} value={domain} onChange={certificate}>
        <option value="">{t("proxies.panelCertificate")}</option>
        <option value="__own">{t("settings.ownCertificate")}</option>
        {(settings?.certificates ?? []).map((domain) => <option key={domain} value={domain}>{domain}</option>)}
      </Pick><div />
      <Line id="proxy-certificate" preview={t("proxies.help.certificate")} caption={t("settings.certificate")} value={draft.certificate} fault={fault("certificate")} onChange={(value) => put({ certificate: value })} wide />
      <Line id="proxy-certificate-key" preview={t("proxies.help.certificateKey")} caption={t("settings.certificateKey")} value={draft.certificateKey} onChange={(value) => put({ certificateKey: value })} wide />
      <Line id="proxy-server-name" preview={t("proxies.help.serverName")} caption={t("proxies.serverName")} value={draft.serverName} fault={fault("serverName")} onChange={(serverName) => put({ serverName })} />
      <Line id="proxy-pin" preview={t("proxies.help.pin")} caption={t("proxies.pin")} value={draft.pin} fault={fault("pin")} onChange={(pin) => put({ pin })} />
    </Part>
    </fieldset>
    <FormFooter error={uncertain || server?.field ? null : save.error}
      message={uncertain ? t("proxies.createUnconfirmed") : undefined} leave={leave} busy={save.isPending}
      removal={start.id > 0 ? (controls) => <ProxyRemove {...controls} held={start} back={back} /> : undefined}>
      <button type="button" className={secondary} disabled={!edited || save.isPending} onClick={() => { save.reset(); restart() }}>{t("geo.cancel")}</button>
      <button type="button" className={primary} disabled={(!uncertain && (!edited || !valid)) || save.isPending}
        onClick={() => !uncertain && start.opened && (start.listenPort || start.port) !== listenPort ? setAsking(true) : void send()}>
        {t(uncertain ? "proxies.retryCreate" : "geo.save")}
      </button>
    </FormFooter>
    {prompt}
    {asking && <KeepQuestion ports={[`${start.listenPort || start.port}/${start.transport === "quic" ? "udp" : "tcp"}`]} onAnswer={(keep) => void send(keep)} onCancel={() => setAsking(false)} />}
  </div>
}

function ProxyRemove({ held, back, cancel, removed }: RemovalControls & { held: TransportProxy; back: string }) {
  const t = useText()
  const remove = useRemoveProxy()

  return <ConfirmRemoval title={t("proxies.remove", { name: held.displayName || held.name })} mutation={remove} onCancel={cancel}
    target={held.id} onSuccess={() => removed(back)} />
}
