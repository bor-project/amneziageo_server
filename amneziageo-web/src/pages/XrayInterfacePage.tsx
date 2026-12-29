import { useState } from "react"
import { Link, useLocation, useNavigate, useParams } from "react-router-dom"
import { v4 } from "uuid"
import { reason } from "@/api/auth"
import { useInstallation } from "@/api/components"
import { scopes } from "@/api/scopes"
import { useXrayApply, useXrayInterfaces, useXrayPreview, useXrayRetry } from "@/api/xrayInterfaces"
import type { XrayAction, XrayFields, XrayInterface, XrayInterfacePreview, XrayInterfaceRequest } from "@/api/xrayInterfaces"
import { Dialog } from "@/components/Dialog"
import { useEditorExit } from "@/components/EditorExit"
import { RequestProblem } from "@/components/RequestProblem"
import { Rows } from "@/components/Rows"
import { Part, Shown } from "@/components/fields"
import { useTail } from "@/components/crumbs"
import { card, danger, field, label, primary, secondary, tool } from "@/components/styles"
import { XrayConfigurations } from "@/components/XrayConfigurations"
import { XrayInterfaceForm } from "@/components/XrayInterfaceFields"
import { xrayProfile } from "@/components/xrayLinks"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { useSpot } from "@/store/spots"

type Proposal = { request: XrayInterfaceRequest; impact: XrayInterfacePreview }

const verbs: Record<XrayAction, TextKey> = {
  create: "xrayInterface.create",
  edit: "xrayInterface.edit",
  switch: "xrayInterface.changeState",
  detach: "xrayInterface.detach",
  delete: "xrayInterface.delete",
}

const changed: Record<XrayInterfacePreview["changes"][number], TextKey> = {
  binding: "xrayInterface.binding",
  name: "configs.name",
  listen: "xrayInterface.listener",
  transport: "xrayInterface.connection",
  reality: "xrayInterface.reality",
  publication: "xrayInterface.publication",
  management: "xrayInterface.managed",
  state: "xrayInterface.changeState",
}

export function InterfaceType({ xray }: { xray: boolean }) {
  const t = useText()
  const navigate = useNavigate()

  return <div className={"mt-4 max-w-md p-4 " + card}>
    <label htmlFor="interface-type" className={label}>{t("xrayInterface.type")}</label>
    <select id="interface-type" className={"mt-1 " + field} value={xray ? "xray" : "awg"}
      onChange={(event) => navigate(event.target.value === "xray" ? "/interfaces/xray/new" : "/interfaces/new", { replace: true })}>
      <option value="awg">AmneziaWG</option>
      <option value="xray">Xray</option>
    </select>
  </div>
}

export function XrayInterfaceRows({ find }: { find: string }) {
  const t = useText()
  const query = useXrayInterfaces()
  const all = query.data?.items ?? []
  const filter = find.trim().toLowerCase()
  if (query.error && !query.data) {
    return <div className="mt-4" role="alert"><RequestProblem error={query.error} /></div>
  }
  if (all.length === 0) {
    return null
  }

  return <section className={"mt-4 " + card}>
    <h2 className="px-4 pt-3 pb-2 text-sm font-semibold text-ink">Xray</h2>
    <Rows name="xray-interface" items={all.filter((one) => [one.name, one.listen, one.port, one.publishedHost, transport(one)]
      .some((value) => String(value ?? "").toLowerCase().includes(filter)))} keyOf={(one) => one.id}
      columns={[
        {
          key: "name", lead: true, caption: t("configs.name"), sort: (one) => one.name,
          cell: (one) => <Link className="font-semibold text-brand-ink hover:text-brand-lit" to={"/interfaces/xray/" + one.id}>{one.name}</Link>,
        },
        { key: "mode", caption: t("xrayInterface.connection"), cell: (one) => transport(one) },
        { key: "listen", caption: t("xrayInterface.listener"), cell: (one) => endpoint(one.listen, one.port) },
        { key: "public", caption: t("xrayInterface.publication"), cell: (one) => endpoint(one.publishedHost, one.publishedPort) },
        { key: "state", caption: t("xrayInterface.changeState"), cell: (one) => one.pendingAction ? t("xrayInterface.pending") : stateCaption(t, one.enabled) },
      ]}
    />
  </section>
}

export function XrayInterfacePage() {
  const { inboundId } = useParams()
  return <InterfaceEditor key={inboundId ?? "new"} inboundId={inboundId} />
}

function InterfaceEditor({ inboundId }: { inboundId?: string }) {
  const t = useText()
  const navigate = useNavigate()
  const user = useAppSelector((state) => state.auth.user)
  const manager = holds(user, scopes.manageInterfaces)
  const query = useXrayInterfaces()
  const preview = useXrayPreview()
  const apply = useXrayApply()
  const retry = useXrayRetry()
  const [id] = useState(() => v4())
  const [initial] = useState(newFields)
  const [proposed, propose] = useState<Proposal | null>(null)
  const location = useLocation()
  const createClient = location.state?.createClient === "xray" && holds(user, scopes.manageClients)
  const clients = useSpot("/clients/xray")
  const installation = useInstallation()
  const [outcome, setOutcome] = useState<"saved" | "recorded" | "pending" | null>(() =>
    (location.state as { xrayOutcome?: "saved" | "recorded" | "pending" } | null)?.xrayOutcome ?? null)
  const [epoch, setEpoch] = useState(0)
  const [dirty, setDirty] = useState(false)
  const [discard, setDiscard] = useState(false)
  const [refreshing, setRefreshing] = useState(false)
  const list = query.data
  const held = inboundId === undefined ? undefined : list?.items.find((one) => one.id === inboundId)
  const busy = preview.isPending || apply.isPending || retry.isPending || refreshing
  const changeError = preview.error ?? apply.error ?? retry.error ?? query.error
  const { leave, prompt } = useEditorExit(dirty, busy)
  useTail([{ label: held?.name ?? t("xrayInterface.title") }])

  function submit(action: XrayAction, current?: XrayInterface, fields?: XrayFields) {
    const panelId = held?.panelId ?? list?.panelId
    if (!panelId || busy || (dirty && action !== "edit" && action !== "create")) {
      return
    }

    setOutcome(null)
    apply.reset()
    retry.reset()
    const request: XrayInterfaceRequest = {
      id: held?.id ?? id, panelId, action, fields, inboundId: current?.inboundId,
      originalRevision: current?.revision,
      enabled: action === "switch" ? current?.enabled !== true : undefined,
    }
    preview.mutate(request, { onSuccess: (impact) => propose({ request, impact }) })
  }

  function resetEditor() {
    setDirty(false)
    setEpoch((value) => value + 1)
  }

  async function refreshed() {
    setDiscard(false)
    setRefreshing(true)
    try {
      const current = await query.refetch()
      if (current.isSuccess) {
        preview.reset()
        apply.reset()
        retry.reset()
        resetEditor()
      }
    } finally {
      setRefreshing(false)
    }
  }

  function openClient(id: string) {
    leave(() => navigate(clients, { replace: true, state: { clientInbound: id } }))
  }

  function commit(proposal: Proposal) {
    apply.mutate({ ...proposal.request, revision: proposal.impact.revision }, {
      onSuccess: (result) => {
        propose(null)
        preview.reset()
        setOutcome(result.state)
        if (proposal.request.action === "detach" || proposal.request.action === "delete") {
          leave(() => navigate("/interfaces", { replace: true }))
        } else if (createClient && proposal.request.action === "create" && result.state === "recorded") {
          openClient(result.id)
        } else if (inboundId === undefined) {
          const state = { xrayOutcome: result.state, createClient: createClient ? "xray" : undefined }
          leave(() => navigate("/interfaces/xray/" + result.id, { replace: true, state }))
        } else if (proposal.request.action === "edit" || !dirty) {
          resetEditor()
        }
      },
      onError: () => { propose(null); preview.reset() },
    })
  }

  if (query.error && !list) {
    return <div className="mt-4" role="alert"><RequestProblem error={query.error} /></div>
  }
  if (!list) {
    return <div className="mt-4 text-sm text-muted">{t("configs.loading")}</div>
  }
  if (inboundId && !held) {
    return <div className="mt-4 space-y-3">
      <RequestProblem word="xrayInterface.error.missing" />
      <Link to="/interfaces" className={tool}>{t("nav.interfaces")}</Link>
    </div>
  }

  return <div className="space-y-4 pb-6">
    {inboundId === undefined && installation.installed("amnezia") && <InterfaceType xray />}
    {list.problem && <div role="alert" className="mt-4"><RequestProblem word={reason(list.problem)} /></div>}
    {!held && manager && !list.problem && (list.panelId && list.canCreate ? (
      <XrayInterfaceForm key={epoch} start={initial} hasKey={false} busy={busy} onDirty={setDirty} onReview={(fields) => submit("create", undefined, fields)} />
    ) : <RequestProblem word={list.coreState === "missing" ? "xray.error.missing" : "xrayInterface.error.readOnly"} />)}
    {held && <>
      <Part title={t("xrayInterface.summary")}>
        <Shown id="xray-view-transport" caption={t("xrayInterface.connection")} value={transport(held)} />
        <Shown id="xray-tag" caption={t("xrayInterface.tag")} value={held.tag} />
        <Shown id="xray-state" caption={t("xrayInterface.changeState")} value={stateCaption(t, held.enabled)} />
        <Shown id="xray-runtime" caption={t("xrayInterface.runtime")} value={t(`xray.${list.coreState ?? "unknown"}`)} />
      </Part>
      {held.pendingAction && <div className={"p-4 " + card} role="status">
        <p>{t("xrayInterface.pending")}</p>
        {held.operationError && <p className="mt-2"><RequestProblem word={reason(held.operationError)} /></p>}
        <button type="button" className={"mt-3 " + secondary} disabled={busy || dirty} onClick={() => retry.mutate(held.id, {
          onSuccess: (result) => {
            if (held.pendingAction === "delete" && result.state === "recorded") leave(() => navigate("/interfaces", { replace: true }))
            else if (createClient && held.pendingAction === "create" && result.state === "recorded") openClient(result.id)
            else { setOutcome(result.state); resetEditor() }
          },
        })}>{t("xrayInterface.retry")}</button>
      </div>}
      {held.canEdit && held.fields && (!held.pendingAction || dirty) ? (
        <BoundForm key={held.id + "/" + epoch} held={held} busy={busy || !!held.pendingAction} onDirty={setDirty}
          submit={(fields, base) => submit("edit", base, fields)} />
      ) : <Profile one={held} />}
      {manager && !held.pendingAction && <div className="flex flex-wrap gap-2">
        {held.canEdit && <button type="button" className={secondary} disabled={busy || dirty} onClick={() => submit("switch", held)}>
          {t(held.enabled ? "action.turnOff" : "action.turnOn")}
        </button>}
        {list.panelId && held.panelId !== list.panelId && <button type="button" className={secondary} disabled={busy || dirty}
          onClick={() => submit("detach", held)}>{t("xrayInterface.detach")}</button>}
        {held.canDelete && <button type="button" className={danger} disabled={busy || dirty} onClick={() => submit("delete", held)}>{t("xrayInterface.delete")}</button>}
      </div>}
    </>}
    {dirty && <button className={secondary} disabled={busy} type="button" onClick={() => setDiscard(true)}>{t("configs.discardChange")}</button>}
    {held?.mode === "managed" && held.protocol && held.inboundId !== null && !held.pendingAction && holds(user, scopes.manageClients) &&
      <XrayConfigurations inbound={held.id} />}
    {outcome && <p role="status" className="text-sm text-ink-soft">{t(outcome === "recorded" ? "xrayInterface.recorded" : outcome === "saved" ? "xrayInterface.saved" : "xrayInterface.pending")}</p>}
    {changeError && <div role="alert" className="flex flex-wrap items-center gap-2">
      <RequestProblem error={changeError} />
      <button type="button" className={tool} disabled={busy} onClick={() => dirty ? setDiscard(true) : void refreshed()}>{t("xrayInterface.refresh")}</button>
    </div>}
    {proposed && <Review proposal={proposed} locked={apply.isPending} cancel={() => { propose(null); preview.reset() }} confirm={() => commit(proposed)} />}
    {discard && <Dialog title={t("editor.unsaved")} onClose={() => setDiscard(false)}
      actions={<div className="grid w-full auto-rows-fr gap-2 min-[480px]:grid-cols-2">
        <button type="button" className={secondary} onClick={() => setDiscard(false)}>{t("editor.stay")}</button>
        <button type="button" className={danger} disabled={busy} onClick={() => void refreshed()}>{t("configs.discardChange")}</button>
      </div>} />}
    {prompt}
  </div>
}

function BoundForm({ held, busy, submit, onDirty }: {
  held: XrayInterface
  busy: boolean
  submit: (fields: XrayFields, base: XrayInterface) => void
  onDirty: (dirty: boolean) => void
}) {
  const [base] = useState(held)
  return <XrayInterfaceForm start={base.fields!} hasKey={base.hasPrivateKey} busy={busy} onDirty={onDirty} onReview={(fields) => submit(fields, base)} />
}

function Profile({ one }: { one: XrayInterface }) {
  const t = useText()

  return <Part title={t("xrayInterface.listener")}>
    <Shown id="xray-view-listen" caption={t("xrayInterface.listen")} value={endpoint(one.listen, one.port)} />
    <Shown id="xray-view-public" caption={t("xrayInterface.publication")} value={endpoint(one.publishedHost, one.publishedPort)} />
    <Shown id="xray-view-clients" caption={t("configs.clients")} value={one.clients?.toString() ?? "—"} />
    {one.fields?.target && <>
      {(one.fields.transport || one.transport) === "xhttp" &&
        <Shown id="xray-view-path" caption={t("xrayInterface.path")} value={one.fields.path} />}
      <Shown id="xray-view-target" caption={t("xrayInterface.target")} value={one.fields.target} />
    </>}
  </Part>
}

function Review({ proposal, locked, cancel, confirm }: { proposal: Proposal; locked: boolean; cancel: () => void; confirm: () => void }) {
  const t = useText()
  const { impact, request } = proposal
  const title = request.action === "switch" ? t(request.enabled ? "action.turnOn" : "action.turnOff") : t(verbs[request.action])
  const blocked = impact.blocked !== null
  const actions = blocked ? "grid w-full" : "grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2"
  return <Dialog title={title} onClose={() => { if (!locked) cancel() }} actions={
    <div className={actions}>
      <button className={secondary} type="button" disabled={locked} onClick={cancel}>{t("configs.cancel")}</button>
      {!blocked && <button type="button" className={request.action === "delete" ? danger : primary} disabled={locked} onClick={confirm}>{t("configs.applyNow")}</button>}
    </div>
  }>
    <div className="space-y-2 break-words">
      <p className="font-semibold">{impact.name}</p>
      {request.fields && <p>{xrayProfile(request.fields.protocol, request.fields.transport, request.fields.security, request.fields.flow)}</p>}
      {request.action !== "detach" && <p>{t("xrayInterface.clients", { total: impact.clients, active: impact.activeClients })}</p>}
      {impact.changes.length > 0 && <p>{impact.changes.map((item) => t(changed[item])).join(", ")}</p>}
      {impact.dependencies.fallBacks && <p>{t("xrayInterface.fallbacks")}</p>}
      {impact.dependencies.hosts && <p>{t("xrayInterface.hostGroups")}</p>}
      {impact.dependencies.rules && <p>{t("xrayInterface.routing")}</p>}
      {blocked && <RequestProblem word={reason(impact.blocked!)} />}
    </div>
  </Dialog>
}

function endpoint(host: string | null, port: number | null) {
  if (!host) return port === null ? "—" : String(port)
  if (port === null) return host
  return (host.includes(":") && !host.startsWith("[") ? "[" + host + "]" : host) + ":" + port
}

function stateCaption(t: ReturnType<typeof useText>, enabled: boolean | null) {
  return t(enabled === null ? "xray.unknown" : enabled ? "xrayInterface.enabled" : "xrayInterface.disabled")
}

function transport(one: XrayInterface) {
  return xrayProfile(one.fields?.protocol || one.protocol, one.fields?.transport || one.transport,
    one.fields?.security || one.security, one.fields?.flow)
}

function newFields(): XrayFields {
  const bytes = crypto.getRandomValues(new Uint8Array(8))
  const random = Array.from(bytes, (byte) => byte.toString(16).padStart(2, "0")).join("")
  return {
    protocol: "vless", transport: "xhttp", security: "reality", flow: "",
    name: "", listen: "", port: 8443, host: "", path: "/", mode: "auto", target: "", serverNames: [],
    shortIds: [random], privateKey: null, publishedHost: "", publishedPort: null,
  }
}
