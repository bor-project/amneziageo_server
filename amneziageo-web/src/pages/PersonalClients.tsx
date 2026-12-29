import { useState } from "react"
import { Link, useNavigate, useParams, useSearchParams } from "react-router-dom"
import { useDirectory } from "@/api/personal"
import type { Directory } from "@/api/personal"
import { scopes } from "@/api/scopes"
import { Find } from "@/components/fields"
import { useTail } from "@/components/crumbs"
import { HeadActions } from "@/components/Section"
import { RequestProblem } from "@/components/RequestProblem"
import { Arrow, ProfileTypes, TemplateName, Visit } from "@/components/PersonalParts"
import { queuedProfiles, subscriptionTargets } from "@/components/personal"
import { card, fieldBox, tool } from "@/components/styles"
import { PersonalEditor, TargetEditor } from "@/components/PersonalEditor"
import { OwnerTraffic } from "@/components/OwnerTraffic"
import { OwnerDetails, ProfileQueue } from "@/components/OwnerDetails"
import { useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { useSpot } from "@/store/spots"

export function PersonalClients() {
  const directory = useDirectory()
  return <section className="mt-4 space-y-4">
    <LoadState query={directory} />
    {directory.data && <People data={directory.data} query={directory} />}
  </section>
}

type DirectoryQuery = ReturnType<typeof useDirectory>

function LoadState({ query }: { query: DirectoryQuery }) {
  const t = useText()
  if (query.error) return <div role="alert" className="space-y-2 text-sm text-alarm">
    <div><RequestProblem error={query.error} /></div>
    <Refresh query={query} />
  </div>
  if (!query.data) return <p role="status" className="text-sm text-muted">{t("page.loading")}</p>
  return null
}

function Refresh({ query }: { query: DirectoryQuery }) {
  const t = useText()
  return <button type="button" className={tool} disabled={query.isFetching} onClick={() => void query.refetch()}>
    {t("xrayClient.refresh")}
  </button>
}

function People({ data, query }: { data: Directory; query: DirectoryQuery }) {
  const t = useText()
  const [params, setParams] = useSearchParams()
  const find = params.get("name") ?? ""
  const plan = params.get("plan") ?? ""
  const needle = find.trim().toLowerCase()
  const list = data.owners.filter((one) => (!plan || String(one.templateId ?? "default") === plan) &&
    one.name.toLowerCase().includes(needle))
  const pending = queuedProfiles(data).length
  const grid = "items-center gap-x-3 gap-y-1 px-4 py-3 grid-cols-[minmax(0,1fr)_auto_1rem] sm:grid-cols-[minmax(0,2fr)_minmax(0,1fr)_minmax(0,1fr)_1rem]"

  function filter(key: string, value: string) {
    const next = new URLSearchParams(params)
    if (value) next.set(key, value)
    else next.delete(key)
    setParams(next, { replace: true })
  }

  return <>
    <div className="flex flex-wrap items-center gap-2">
      <Find value={find} onChange={(value) => filter("name", value)} className="w-full sm:w-64" />
      <select aria-label={t("clients.template")} className={`min-w-0 max-w-full sm:w-56 ${fieldBox}`} value={plan}
        onChange={(event) => filter("plan", event.target.value)}>
        <option value="">{t("clients.everyTemplate")}</option>
        {data.templates.map((entry) => <option key={entry.id ?? "default"} value={entry.id ?? "default"}>
          {entry.id === null ? t("clients.noTemplate") : entry.name}
        </option>)}
      </select>
      <Refresh query={query} />
      <Link to="/clients/queue" className={`ml-auto text-sm hover:underline ${pending ? "text-warn" : "text-brand-ink"}`}>
        {t("personal.queue")} · {pending} ›
      </Link>
    </div>
    <div className={`divide-y divide-line overflow-hidden text-sm ${card}`}>
      <div className={`hidden bg-hover text-xs text-muted sm:grid ${grid}`}>
        <span>{t("clients.name")}</span><span>{t("clients.template")}</span><span>{t("personal.profiles")}</span>
      </div>
      {list.map((owner) => {
        const template = data.templates.find((entry) => entry.id === owner.templateId)
        const devices = owner.devices.filter((one) => one.allowed && !one.revoked).length
        const waiting = owner.devices.filter((one) => !one.allowed && !one.revoked).length
        return <Link key={owner.id} to={`/clients/personal/${owner.id}`} className={`grid ${grid} hover:bg-hover`}>
          <span className="min-w-0 wrap-anywhere">
            <span className="font-semibold">{owner.name}</span>
            <span className="mt-1 block text-xs text-muted">
              {owner.enabled ? t("personal.deviceCount", { count: devices }) : t("personal.disabled")}
              {owner.enabled && !owner.published && ` · ${t("personal.paused")}`}
            </span>
            {waiting > 0 && <span className="text-xs text-warn">{t("personal.requests", { count: waiting })}</span>}
          </span>
          <span className="col-start-1 row-start-2 text-xs wrap-anywhere text-muted sm:col-auto sm:row-auto sm:text-sm sm:text-body">
            {template && <TemplateName template={template} />}
          </span>
          <span className="row-span-2 max-w-24 sm:row-auto sm:max-w-none"><ProfileTypes items={subscriptionTargets(owner)} /></span>
          <span className="row-span-2 sm:row-auto"><Arrow /></span>
        </Link>
      })}
      {!list.length && <div className="p-5 text-muted">{t("clients.empty")}</div>}
    </div>
    {!data.owners.length && <div className={`overflow-hidden text-sm ${card}`}>
      <Visit title={t("tab.templates")} to="/clients/templates">{t("personal.interfaces")}</Visit>
    </div>}
  </>
}

type View = "owner" | "traffic" | "subscription" | "devices" | "interfaces" | "new" | "edit" | "queue"

export function PersonalPage({ view }: { view: View }) {
  const t = useText()
  const navigate = useNavigate()
  const back = useSpot("/clients")
  const templates = useSpot("/clients/templates")
  const query = useDirectory()
  const { ownerId, templateId } = useParams()
  const may = holds(useAppSelector((state) => state.auth.user), scopes.manageClients)
  const [revision, setRevision] = useState(0)
  const data = query.data
  const owner = data?.owners.find((row) => row.id === ownerId)
  const template = data?.templates.find((row) => String(row.id ?? "default") === templateId)
  const editing = view === "new" || view === "edit" || view === "interfaces"
  const title = view === "owner" ? owner?.name ?? t("nav.clients")
    : view === "new" ? t("clients.newTitle")
    : view === "edit" ? t("personal.edit")
    : view === "traffic" ? t("traffic.title")
    : view === "subscription" ? t("clients.subscription")
    : view === "interfaces" ? t("personal.interfaces")
    : view === "devices" ? t("personal.devices") : t("personal.queue")
  const ownerPage = `/clients/personal/${ownerId}`
  const parent = owner && view !== "owner" ? [{ label: owner.name, to: ownerPage, heading: title }] : []
  useTail([...parent, { label: title }])

  async function reload() {
    const result = await query.refetch()
    if (result.isSuccess) setRevision((value) => value + 1)
  }

  function content(directory: Directory) {
    const key = `${view}:${ownerId ?? templateId}:${revision}`
    if (view === "traffic" && owner) {
      return <OwnerTraffic key={owner.id} owner={owner} interfaces={directory.interfaces} may={may} />
    }
    if (view === "queue") return <ProfileQueue data={directory} may={may} />
    if (view === "interfaces" && template) {
      return <TargetEditor key={key} data={directory} template={template} may={may} close={() => navigate(templates)} reload={reload} />
    }
    if (view === "new" || (view === "edit" && owner)) {
      return <PersonalEditor key={key} data={directory} owner={owner} reload={reload}
        close={() => navigate(owner ? ownerPage : back)} saved={(id) => navigate(`/clients/personal/${id}`, { replace: true })} />
    }
    if (owner && (view === "owner" || view === "devices" || view === "subscription")) {
      return <OwnerDetails key={key} view={view} data={directory} owner={owner} may={may} reload={reload} />
    }
    return <div className="space-y-2 text-sm">
      <p role="alert" className="text-alarm">{t("personal.missing")}</p>
      <Link className="text-brand-ink" to={view === "interfaces" ? templates : back}>{t("action.backToList")}</Link>
    </div>
  }

  return <div className="mt-4 space-y-4">
    <LoadState query={query} />
    {!editing && view !== "traffic" && data && <HeadActions><Refresh query={query} /></HeadActions>}
    {data && content(data)}
  </div>
}
