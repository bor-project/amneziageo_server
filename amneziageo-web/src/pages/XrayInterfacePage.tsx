import { useState } from "react"
import { Link, useLocation, useNavigate, useParams } from "react-router-dom"
import { v4 } from "uuid"
import { reason } from "@/api/auth"
import { useInstallation } from "@/api/components"
import { scopes } from "@/api/scopes"
import { useXrayApply, useXrayInterfaces, useXrayPreview, useXrayRetry } from "@/api/xrayInterfaces"
import type { XrayAction, XrayFields, XrayInterface, XrayInterfacePreview, XrayInterfaceRequest } from "@/api/xrayInterfaces"
import { Dialog } from "@/components/Dialog"
import { RequestProblem } from "@/components/RequestProblem"
import { Rows } from "@/components/Rows"
import { Part, Shown } from "@/components/fields"
import { useTail } from "@/components/crumbs"
import { card, danger, field, label, primary, secondary, tool } from "@/components/styles"
import { XrayConfigurations } from "@/components/XrayConfigurations"
import { XrayInterfaceForm } from "@/components/XrayInterfaceFields"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

type Proposal = { request: XrayInterfaceRequest; impact: XrayInterfacePreview }

const verbs: Record<XrayAction, TextKey> = {
  create: "xrayInterface.create",
  attach: "xrayInterface.attach",
  manage: "xrayInterface.manage",
  edit: "xrayInterface.edit",
  switch: "xrayInterface.changeState",
  detach: "xrayInterface.detach",
  delete: "xrayInterface.delete",
}

const changed: Record<XrayInterfacePreview["changes"][number], TextKey> = {
  binding: "xrayInterface.binding",
  name: "configs.name",
  listen: "xrayInterface.listener",
  transport: "xrayInterface.transport",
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
  if (all.length === 0) {
    return null
  }

  return <section className={"mt-4 " + card}>
    <h2 className="px-4 pt-3 pb-2 text-sm font-semibold text-ink">Xray</h2>
    <Rows name="xray-interface" items={all.filter((one) => [one.name, one.listen, one.port, one.publishedHost, one.protocol]
      .some((value) => String(value ?? "").toLowerCase().includes(filter)))} keyOf={(one) => one.id}
      columns={[
        {
          key: "name", lead: true, caption: t("configs.name"), sort: (one) => one.name,
          cell: (one) => <Link className="font-semibold text-brand-ink hover:text-brand-lit" to={"/interfaces/xray/" + one.id}>{one.name}</Link>,
        },
        { key: "mode", caption: t("xrayInterface.type"), cell: (one) => t(one.mode === "managed" ? "xrayInterface.managed" : "xrayInterface.observed") },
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
  const [selection, select] = useState("")
  const [proposed, propose] = useState<Proposal | null>(null)
  const location = useLocation()
  const installation = useInstallation()
  const [outcome, setOutcome] = useState<"saved" | "recorded" | "pending" | null>(() =>
    (location.state as { xrayOutcome?: "saved" | "recorded" | "pending" } | null)?.xrayOutcome ?? null)
  const [epoch, setEpoch] = useState(0)
  const list = query.data
  const held = inboundId === undefined ? undefined : list?.items.find((one) => one.id === inboundId)
  const candidate = list?.available.find((one) => String(one.inboundId) === selection)
  const busy = preview.isPending || apply.isPending || retry.isPending
  const changeError = preview.error ?? apply.error ?? retry.error
  useTail([{ label: held?.name ?? t("xrayInterface.title") }])

  function submit(action: XrayAction, current?: XrayInterface, fields?: XrayFields) {
    const panelId = held?.panelId ?? list?.panelId
    if (!panelId || busy) {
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

  function refreshed() {
    void query.refetch().then(() => setEpoch((value) => value + 1))
  }

  function commit(proposal: Proposal) {
    apply.mutate({ ...proposal.request, revision: proposal.impact.revision }, {
      onSuccess: (result) => {
        propose(null)
        preview.reset()
        setOutcome(result.state)
        setEpoch((value) => value + 1)
        if (proposal.request.action === "detach" || proposal.request.action === "delete") {
          navigate("/interfaces", { replace: true })
        } else if (inboundId === undefined) {
          navigate("/interfaces/xray/" + result.id, { replace: true, state: { xrayOutcome: result.state } })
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
    {list.problem && list.problem !== "xray-not-configured" && (
      <div role="alert" className="mt-4"><RequestProblem word={reason(list.problem)} /></div>
    )}
    {!held && manager && list.panelId === null && list.problem === "xray-not-configured" && <div className={"p-4 " + card}>
      <RequestProblem word="xray.error.not-configured" />
      {holds(user, scopes.manageAccess) && <Link to="/settings/xray" className={"mt-2 " + tool}>{t("xray.title")}</Link>}
    </div>}
    {!held && manager && list.panelId !== null && <>
      <Part title={t("xrayInterface.binding")}>
        <Shown id="xray-panel" caption={t("xrayInterface.panel")} value={list.address ?? ""} wide />
        <div>
          <label htmlFor="xray-existing" className={label}>{t("xrayInterface.inbound")}</label>
          <select id="xray-existing" value={selection} className={"mt-1 " + field} disabled={busy}
            onChange={(event) => select(event.target.value)}>
            <option value="">{t("xrayInterface.create")}</option>
            {list.available.map((one) => <option key={one.inboundId} value={String(one.inboundId)}>{one.name + " · " + one.tag}</option>)}
          </select>
        </div>
      </Part>
      {candidate ? <>
        <Profile one={candidate} />
        <button type="button" className={primary} disabled={busy} onClick={() => submit("attach", candidate)}>{t("xrayInterface.preview")}</button>
      </> : list.canCreate ? (
        <XrayInterfaceForm key={epoch} start={initial} hasKey={false} busy={busy} onReview={(fields) => submit("create", undefined, fields)} />
      ) : <RequestProblem word="xrayInterface.error.readOnly" />}
    </>}
    {held && <>
      <Part title={t("xrayInterface.summary")}>
        <Shown id="xray-linked-panel" caption={t("xrayInterface.panel")} value={list.panelId === held.panelId ? list.address ?? held.panelId : held.panelId} />
        <Shown id="xray-tag" caption={t("xrayInterface.tag")} value={held.tag} />
        <Shown id="xray-mode-read" caption={t("xrayInterface.binding")} value={t(held.mode === "managed" ? "xrayInterface.managed" : "xrayInterface.observed")} />
        <Shown id="xray-state" caption={t("xrayInterface.changeState")} value={stateCaption(t, held.enabled)} />
        <Shown id="xray-runtime" caption={t("xrayInterface.runtime")} value={runtimeCaption(t, list.coreState)} />
      </Part>
      {held.pendingAction && <div className={"p-4 " + card} role="status">
        <p>{t("xrayInterface.pending")}</p>
        {held.operationError && <p className="mt-2"><RequestProblem word={reason(held.operationError)} /></p>}
        <button type="button" className={"mt-3 " + secondary} disabled={busy} onClick={() => retry.mutate(held.id, {
          onSuccess: (result) => {
            if (held.pendingAction === "delete" && result.state === "recorded") navigate("/interfaces", { replace: true })
            else { setOutcome(result.state); setEpoch((value) => value + 1) }
          },
        })}>{t("xrayInterface.retry")}</button>
      </div>}
      {held.canEdit && held.fields && !held.pendingAction ? (
        <BoundForm key={held.id + "/" + epoch} held={held} busy={busy} submit={(fields, base) => submit("edit", base, fields)} />
      ) : <Profile one={held} />}
      {manager && !held.pendingAction && <div className="flex flex-wrap gap-2">
        {held.canControl && held.mode === "observed" && <button type="button" className={primary} disabled={busy}
          onClick={() => submit("manage", held)}>{t("xrayInterface.manage")}</button>}
        {held.canEdit && <button type="button" className={secondary} disabled={busy} onClick={() => submit("switch", held)}>
          {t(held.enabled ? "action.turnOff" : "action.turnOn")}
        </button>}
        <button type="button" className={secondary} disabled={busy} onClick={() => submit("detach", held)}>{t("xrayInterface.detach")}</button>
        {held.canDelete && <button type="button" className={danger} disabled={busy} onClick={() => submit("delete", held)}>{t("xrayInterface.delete")}</button>}
      </div>}
    </>}
    {held?.mode === "managed" && held.inboundId !== null && holds(user, scopes.manageClients) && <XrayConfigurations inbound={held.id} />}
    {outcome && <p role="status" className="text-sm text-ink-soft">{t(outcome === "recorded" ? "xrayInterface.recorded" : outcome === "saved" ? "xrayInterface.saved" : "xrayInterface.pending")}</p>}
    {changeError && <div role="alert" className="flex flex-wrap items-center gap-2">
      <RequestProblem error={changeError} />
      <button type="button" className={tool} disabled={busy} onClick={refreshed}>{t("xrayInterface.refresh")}</button>
    </div>}
    {proposed && <Review proposal={proposed} locked={apply.isPending} cancel={() => { propose(null); preview.reset() }} confirm={() => commit(proposed)} />}
  </div>
}

function BoundForm({ held, busy, submit }: { held: XrayInterface; busy: boolean; submit: (fields: XrayFields, base: XrayInterface) => void }) {
  const [base] = useState(held)
  return <XrayInterfaceForm start={base.fields!} hasKey={base.hasPrivateKey} busy={busy} onReview={(fields) => submit(fields, base)} />
}

function Profile({ one }: { one: XrayInterface }) {
  const t = useText()

  return <Part title={t("xrayInterface.listener")}>
    <Shown id="xray-view-protocol" caption={t("xrayInterface.transport")} value={[one.protocol, one.transport, one.security].filter(Boolean).join(" + ")} />
    <Shown id="xray-view-listen" caption={t("xrayInterface.listen")} value={endpoint(one.listen, one.port)} />
    <Shown id="xray-view-public" caption={t("xrayInterface.publication")} value={endpoint(one.publishedHost, one.publishedPort)} />
    <Shown id="xray-view-clients" caption={t("configs.clients")} value={one.clients?.toString() ?? "—"} />
    {one.fields?.target && <>
      <Shown id="xray-view-path" caption={t("xrayInterface.path")} value={one.fields.path} />
      <Shown id="xray-view-target" caption={t("xrayInterface.target")} value={one.fields.target} />
    </>}
  </Part>
}

function Review({ proposal, locked, cancel, confirm }: { proposal: Proposal; locked: boolean; cancel: () => void; confirm: () => void }) {
  const t = useText()
  const { impact, request } = proposal
  const title = request.action === "switch" ? t(request.enabled ? "action.turnOn" : "action.turnOff") : t(verbs[request.action])
  const blocked = impact.blocked !== null
  const actions = blocked ? "grid w-full" : "grid w-full grid-cols-1 gap-2 min-[450px]:grid-cols-2 min-[450px]:auto-rows-fr"
  return <Dialog title={title} onClose={() => { if (!locked) cancel() }} actions={
    <div className={actions}>
      <button className={secondary} type="button" disabled={locked} onClick={cancel}>{t("configs.cancel")}</button>
      {!blocked && <button type="button" className={request.action === "delete" ? danger : primary} disabled={locked} onClick={confirm}>{t("configs.applyNow")}</button>}
    </div>
  }>
    <div className="space-y-2 break-words">
      <p className="font-semibold">{impact.name}</p>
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

function runtimeCaption(t: ReturnType<typeof useText>, state: "running" | "stop" | "error" | "unknown" | null) {
  if (state === "stop") return t("xray.stopped")
  if (state === "error") return t("xray.coreError")
  return t("xrayInterface.runtimeUnverified")
}

function newFields(): XrayFields {
  const bytes = crypto.getRandomValues(new Uint8Array(8))
  const random = Array.from(bytes, (byte) => byte.toString(16).padStart(2, "0")).join("")
  return {
    name: "", listen: "", port: 8443, host: "", path: "/", mode: "auto", target: "", serverNames: [],
    shortIds: [random], privateKey: null, publishedHost: "", publishedPort: null,
  }
}
