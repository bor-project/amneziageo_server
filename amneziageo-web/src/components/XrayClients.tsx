import { useEffect, useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { v4 } from "uuid"
import { useLocation, useNavigate, useSearchParams } from "react-router-dom"
import { complaintCode, reason } from "@/api/auth"
import {
  issueXrayConfiguration, listXrayAccounts,
  readXrayAccount, revokeXrayConfiguration, saveXrayPolicy, saveXraySubscription,
} from "@/api/xrayClients"
import type { XrayAccountDetails, XrayConfiguration, XrayPolicy } from "@/api/xrayClients"
import { stringifyXrayJson } from "@/api/xrayJson"
import { useXrayInterfaces } from "@/api/xrayInterfaces"
import type { XrayInterface } from "@/api/xrayInterfaces"
import { AdoptionDialog } from "@/components/AdoptionDialog"
import { PersonalNameDialog } from "@/components/PersonalNameDialog"
import { ClientActions } from "@/components/ClientActions"
import { Dialog } from "@/components/Dialog"
import { ProfileSettingsButton } from "@/components/ProfileSettingsButton"
import { Line } from "@/components/fields"
import { RequestProblem } from "@/components/RequestProblem"
import { card, danger, field, label, primary, secondary } from "@/components/styles"
import { XrayExportQr, XrayLinkQr, XraySubscription } from "@/components/XrayConfigurations"
import { bytes } from "@/format"
import { useText } from "@/i18n"

export function XrayClients() {
  const t = useText()
  const cache = useQueryClient()
  const [params, setParams] = useSearchParams()
  const location = useLocation()
  const navigate = useNavigate()
  const returned: string | undefined = location.state?.clientInbound
  const [creating, setCreating] = useState<string | null>(returned ?? null)
  const accounts = useQuery({
    queryKey: ["xray", "accounts"],
    queryFn: ({ signal }) => listXrayAccounts(signal),
  })
  const inventory = useXrayInterfaces()
  const clients = accounts.data ?? []
  const requested = params.get("id")
  const selected = requested || (clients.length === 1 ? clients[0].id : "")
  const listed = clients.some((client) => client.id === selected)
  const showPicker = clients.length > 1 || (clients.length === 1 && !listed)
  const list = inventory.data
  const interfaces = inventory.error || list?.problem ? [] : (list?.items ?? []).filter((row) =>
    row.mode === "managed" && row.inboundId !== null && row.protocol !== null && !row.pendingAction)
  const canCreate = !!list?.panelId && list.canCreate && list.coreState !== "missing"
  const problem = accounts.error ?? inventory.error
  const loading = !problem && (accounts.isPending || inventory.isPending)
  const unavailable = !!list && !problem && !list.problem && !canCreate && interfaces.length === 0
  const failed = !!problem || !!list?.problem || unavailable
  const missing = !!returned && !interfaces.some((row) => row.id === returned)
  const ready = !loading && !failed && !missing

  useEffect(() => {
    if (returned && ready) {
      void navigate(location.pathname + location.search, { replace: true, preventScrollReset: true })
    }
  }, [returned, ready, location.pathname, location.search, navigate])

  const details = useQuery({
    queryKey: ["xray", "account", selected],
    queryFn: ({ signal }) => readXrayAccount(selected, signal),
    enabled: selected.length > 0,
    retry: false,
    gcTime: 0,
  })
  const refresh = async () => { await cache.invalidateQueries({ queryKey: ["xray"] }) }

  function select(id: string) {
    setCreating(null)
    setParams(id ? { id } : {}, { replace: !!returned })
  }

  return <section className="mt-4 space-y-4">
    <div className={"space-y-3 p-4 " + card}>
      {!loading && <ClientActions target={{ protocol: "xray", open: () => setCreating(interfaces[0].id) }}
        hasClients={clients.length > 0} hasInterface={interfaces.length > 0} canCreateInterface={canCreate}
        failed={failed || missing} refreshing={accounts.isFetching || inventory.isFetching || details.isFetching}
        refresh={() => void refresh()} />}
      {(loading || details.isFetching) && <div role="status">{t("clients.loading")}</div>}
      {problem && <RequestProblem error={problem} />}
      {list?.problem && <RequestProblem word={reason(list.problem)} />}
      {unavailable && <RequestProblem word={list.coreState === "missing" ? "xray.error.missing" : "xrayInterface.error.readOnly"} />}
      {missing && !loading && !failed && !inventory.isFetching && <div className="flex flex-wrap items-center gap-2">
        <RequestProblem word="xrayInterface.error.missing" />
        <button type="button" className={secondary} onClick={() => select(requested ?? "")}>
          {t("configs.cancel")}
        </button>
      </div>}
      {showPicker && (
        <select id="xray-account" aria-label={t("xrayClient.select")} className={field} value={listed ? selected : ""}
          onChange={(event) => select(event.target.value)}>
          <option value="">{t("xrayClient.select")}</option>
          {clients.map((account) => <option key={account.id} value={account.id}>{account.name}</option>)}
        </select>
      )}
    </div>
    {details.error && <RequestProblem error={details.error} />}
    {details.data && <Account key={details.data.id} account={details.data} interfaces={interfaces} refresh={refresh} />}
    {creating && (!returned || ready) && <AccountDialog interfaces={interfaces} initial={creating}
      close={() => setCreating(null)} saved={async (id) => {
        select(id)
        await refresh()
      }} refresh={refresh} />}
  </section>
}

function AccountDialog({ interfaces, initial, close, saved, refresh }: {
  interfaces: XrayInterface[]; initial: string; close: () => void
  saved: (id: string) => Promise<void>; refresh: () => Promise<void>
}) {
  const t = useText()
  const [id] = useState(() => v4())
  const [inbound, setInbound] = useState(initial)
  const [name, setName] = useState("")
  const [subscription, setSubscription] = useState("")
  const mutation = useMutation({
    mutationFn: async () => {
      await issueXrayConfiguration(inbound, { id, name: name.trim(), subscriptionId: subscription.trim() || undefined })
      return id
    },
    onSuccess: saved,
    onError: refresh,
  })
  const title = t("xrayClient.create")
  const valid = interfaces.some((row) => row.id === inbound) && name.trim().length > 0
  const cancel = () => { if (!mutation.isPending) close() }

  return <Dialog title={title} onClose={cancel} actions={<div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
    <button type="button" className={secondary} disabled={mutation.isPending} onClick={cancel}>{t("configs.cancel")}</button>
    <button type="submit" form="xray-account-dialog" className={primary} disabled={!valid || mutation.isPending}>{title}</button>
  </div>}>
    <form id="xray-account-dialog" className="space-y-3" onSubmit={(event) => {
      event.preventDefault()
      if (valid && !mutation.isPending) mutation.mutate()
    }}>
      <InboundPicker id="xray-account-inbound" value={inbound} rows={interfaces} disabled={mutation.isPending} select={setInbound} />
      {interfaces.length === 0 && <div className="flex flex-wrap items-center gap-2" role="alert">
        <RequestProblem word="xrayInterface.error.missing" />
        <button type="button" className={secondary} disabled={mutation.isPending} onClick={() => void refresh()}>
          {t("xrayClient.refresh")}
        </button>
      </div>}
      <Line id="xray-account-name" caption={t("clients.name")} value={name} onChange={setName} disabled={mutation.isPending} />
      <Line id="xray-account-subscription" caption={t("xrayInterface.subscriptionId")} value={subscription} password
        placeholder={t("xrayInterface.newSubscription")} onChange={setSubscription} disabled={mutation.isPending} />
      {mutation.error && <RequestProblem error={mutation.error} />}
    </form>
  </Dialog>
}

function InboundPicker({ id, value, rows, select, disabled }: {
  id: string; value: string; rows: XrayInterface[]; select: (id: string) => void; disabled: boolean
}) {
  const t = useText()
  return <div>
    <label className={label} htmlFor={id}>{t("xrayInterface.title")}</label>
    <select id={id} className={"mt-1 " + field} value={value} onChange={(event) => select(event.target.value)} disabled={disabled}>
      <option value="">{t("xrayClient.selectInbound")}</option>
      {rows.map((row) => <option key={row.id} value={row.id}>{row.name}</option>)}
    </select>
  </div>
}

function Account({ account, interfaces, refresh }: {
  account: XrayAccountDetails; interfaces: XrayInterface[]; refresh: () => Promise<void>
}) {
  const t = useText()
  const [inbound, setInbound] = useState("")
  const [selected, setSelected] = useState("")
  const legacy = account.problem === "xray-panel-changed"
  const available = legacy ? [] : interfaces.filter((row) => !account.configurations.some((variant) => variant.interfaceId === row.id))
  const configuration = account.configurations.find((variant) => variant.id === selected) ?? account.configurations[0]
  const attach = useMutation({
    mutationFn: async (target: string) => issueXrayConfiguration(target, { id: v4(), clientId: account.id }),
    onSettled: refresh,
    onSuccess: () => setInbound(""),
  })

  return <div className="space-y-4">
    <section className={"space-y-3 p-4 " + card}>
      <div className="flex flex-wrap justify-between gap-2">
        <h2 className="font-semibold">{account.name}</h2>
        <span role="status">{t(`xrayClient.state.${account.status}`)}</span>
      </div>
      {account.problem && <RequestProblem word={reason(account.problem)} />}
      {account.traffic && <div className="flex flex-wrap gap-4 text-sm">
        <span>{t("xrayClient.upload")}: {bytes(t, Number(account.traffic.upload))}</span>
        <span>{t("xrayClient.download")}: {bytes(t, Number(account.traffic.download))}</span>
        {account.status === "ip-limited" && !!account.traffic.blockedUntil && <span>
          {t("xrayClient.blockedUntil", { time: new Date(account.traffic.blockedUntil).toLocaleString() })}
        </span>}
      </div>}
      {!legacy && <Policy id={account.id} policy={account.policy} revision={account.policyRevision}
        hosts={account.availableHosts ?? []} refresh={refresh} />}
    </section>
    <section className={"space-y-3 p-4 " + card}>
      <h2 className="font-semibold">{t("xrayInterface.issued")}</h2>
      {available.length > 0 && <form className="grid items-end gap-3 sm:grid-cols-[minmax(0,1fr)_auto]" onSubmit={(event) => {
        event.preventDefault()
        if (inbound && !attach.isPending) attach.mutate(inbound)
      }}>
        <InboundPicker id="xray-attach-inbound" value={inbound} rows={available} select={setInbound} disabled={attach.isPending} />
        <button type="submit" className={secondary} disabled={!available.some((row) => row.id === inbound) || attach.isPending}>
          {t("xrayClient.attach")}
        </button>
      </form>}
      {attach.error && <RequestProblem error={attach.error} />}
      {account.configurations.length > 0 && <div>
        <label className={label} htmlFor="xray-binding">{t("xrayInterface.title")}</label>
        <select id="xray-binding" className={"mt-1 " + field} value={configuration?.id ?? ""} onChange={(event) => setSelected(event.target.value)}>
          {account.configurations.map((variant) => <option key={variant.id} value={variant.id}>{variant.interfaceName}</option>)}
        </select>
      </div>}
      {configuration && <Binding key={configuration.id} configuration={configuration} refresh={refresh} legacy={legacy} />}
    </section>
    {!legacy && <Subscription key={account.subscriptionId} account={account} refresh={refresh} />}
  </div>
}

function Binding({ configuration, refresh, legacy }: { configuration: XrayConfiguration; refresh: () => Promise<void>; legacy: boolean }) {
  const t = useText()
  const [confirm, setConfirm] = useState(false)
  const [assign, setAssign] = useState(false)
  const [rename, setRename] = useState<string | null>(null)
  const retry = useMutation({
    mutationFn: () => {
      const initial = configuration.id === configuration.clientId
      const draft = initial
        ? { id: configuration.id, name: configuration.name, subscriptionId: configuration.subscriptionId }
        : { id: configuration.id, clientId: configuration.clientId }
      return issueXrayConfiguration(configuration.interfaceId, draft)
    },
    onSettled: refresh,
  })
  const remove = useMutation({
    mutationFn: () => revokeXrayConfiguration(configuration.id),
    onSuccess: async () => { setConfirm(false); await refresh() },
  })
  const close = () => { if (!remove.isPending) setConfirm(false) }
  const title = t(legacy ? "xrayClient.unlink" : "xrayInterface.revoke")

  return <>
    <div className="flex flex-wrap items-center gap-2">
      <span className="min-w-0 grow font-medium wrap-anywhere">{configuration.name}</span>
      {!legacy && configuration.ready && <>
        <ProfileSettingsButton id={configuration.id} protocol="xray" name={configuration.name} />
        <button type="button" className={secondary} onClick={() => setRename(configuration.name)}>{t("personal.rename")}</button>
        <button type="button" className={secondary} onClick={() => setAssign(true)}>{t("adoption.action")}</button>
      </>}
      {!legacy && !configuration.ready && <>
        <span>{t("xrayInterface.pending")}</span>
        <button type="button" className={secondary} onClick={() => retry.mutate()} disabled={retry.isPending}>{t("xrayInterface.retry")}</button>
      </>}
      <button type="button" className={danger} onClick={() => setConfirm(true)} disabled={retry.isPending}>{title}</button>
    </div>
    {retry.error && <RequestProblem error={retry.error} />}
    {rename !== null && !legacy && <PersonalNameDialog target={{ kind: "xray", id: configuration.id, name: rename }}
      stale={configuration.name !== rename} close={() => setRename(null)} />}
    {assign && !legacy && <AdoptionDialog initial={[{ protocol: "xray", id: configuration.id }]} close={() => setAssign(false)} />}
    {confirm && <Dialog title={title} onClose={close} actions={<div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} onClick={close} disabled={remove.isPending}>{t("configs.cancel")}</button>
      <button type="button" className={danger} onClick={() => remove.mutate()} disabled={remove.isPending}>{title}</button>
    </div>}>
      <p>{configuration.interfaceName}</p>
      {remove.error && <RequestProblem error={remove.error} />}
    </Dialog>}
    {!legacy && configuration.ready && configuration.links.length === 0 && <RequestProblem word="xrayInterface.configurationUnavailable" />}
    <div className="grid gap-3 md:grid-cols-2">
      {configuration.links.map((link, index) =>
        <XrayLinkQr key={link} value={link} index={index} />)}
    </div>
  </>
}

function Subscription({ account, refresh }: { account: XrayAccountDetails; refresh: () => Promise<void> }) {
  const t = useText()
  const [subscription, setSubscription] = useState(account.subscriptionId)
  const save = useMutation({
    mutationFn: () => saveXraySubscription(account.id, subscription.trim()),
    onSuccess: refresh,
  })
  return <section className={"space-y-3 p-4 " + card}>
    <form className="grid items-end gap-3 sm:grid-cols-[minmax(0,1fr)_auto]" onSubmit={(event) => {
      event.preventDefault()
      if (!save.isPending && subscription.trim() !== account.subscriptionId) save.mutate()
    }}>
      <Line id="xray-account-subscription-edit" caption={t("xrayInterface.subscriptionId")} value={subscription}
        onChange={setSubscription} password disabled={save.isPending} />
      <button type="submit" className={secondary} disabled={save.isPending || subscription.trim() === account.subscriptionId}>{t("clients.save")}</button>
    </form>
    {save.error && <RequestProblem error={save.error} />}
    {account.subscription && <XraySubscription source={account.subscription} views={account.subscriptionViews} links={account.configurations.flatMap((one) => one.links)} />}
    {!account.subscriptionViews && account.mixedSubscription && <XrayExportQr caption={t("xrayClient.mixedSubscription")} value={account.mixedSubscription} tail="mixed-subscription" />}
  </section>
}

function policyInputs(policy: XrayPolicy) {
  return {
    enabled: policy.enabled,
    group: policy.group,
    term: { expiry: localDate(policy.expiryTime), keepRelative: policy.expiryTime < 0 },
    limit: String(policy.trafficLimit),
    ipLimit: String(policy.ipLimit),
    hwidLimit: String(policy.limitHwid ?? 0),
    selection: { hostIds: policy.hostIds ?? [], restricted: !!policy.hostIds?.length },
  }
}

type PolicyChanges = Partial<ReturnType<typeof policyInputs>>
type PolicyVersion = { policy: XrayPolicy; revision: string | null }

function policyEdit(policy: XrayPolicy, revision: string | null, edits: PolicyChanges) {
  const initial = policyInputs(policy)
  const changes = { ...edits }
  for (const key of Object.keys(changes) as (keyof PolicyChanges)[]) {
    if (JSON.stringify(changes[key]) === JSON.stringify(initial[key])) delete changes[key]
  }
  return Object.keys(changes).length ? { policy, revision, changes } : null
}

function Policy({ id, policy: latest, revision, hosts, refresh }: {
  id: string
  policy: XrayPolicy | null
  revision: string | null
  hosts: XrayAccountDetails["availableHosts"]
  refresh: () => Promise<void>
}) {
  const t = useText()
  const [edit, setEdit] = useState<ReturnType<typeof policyEdit>>(null)
  const save = useMutation({
    mutationFn: (next: PolicyVersion) => saveXrayPolicy(id, next.policy, next.revision),
    onSuccess: async () => { await refresh(); setEdit(null) },
    onError: refresh,
  })
  const policy = edit?.policy ?? latest
  if (!policy) return null

  const inputs = { ...policyInputs(policy), ...edit?.changes }
  const { enabled, group, limit, ipLimit, hwidLimit, term: { expiry, keepRelative }, selection: { hostIds, restricted } } = inputs
  const update = (patch: PolicyChanges) => {
    if (!edit && save.error) save.reset()
    setEdit((current) => policyEdit(current?.policy ?? policy, current ? current.revision : revision, { ...current?.changes, ...patch }))
  }
  const stale = edit && latest && (edit.revision !== revision || (!revision && stringifyXrayJson(policy) !== stringifyXrayJson(latest)))
  const conflict = stale || (edit && complaintCode(save.error) === "xray-revision")
  const missing = hostIds.filter((id) => !hosts.some((host) => host.id === id))
  const choices = [...hosts, ...missing.map((id) => ({ id, name: t("xrayClient.missingHost", { id }) }))]
  const timestamp = !edit?.changes.term || keepRelative ? policy.expiryTime : expiry ? Date.parse(expiry) : 0
  const trafficLimit = /^\d{1,19}$/.test(limit) ? BigInt(limit) : -1n
  const draft = {
    enabled, group: group.trim(), expiryTime: timestamp, trafficLimit, ipLimit: Number(ipLimit),
    limitHwid: Number(hwidLimit), hostIds: restricted ? hostIds : [],
  }
  const valid = Number.isFinite(timestamp) && trafficLimit >= 0n && trafficLimit <= 9223372036854775807n
    && /^\d+$/.test(ipLimit) && draft.ipLimit <= 2147483647 && group.trim().length <= 64
    && /^\d+$/.test(hwidLimit) && draft.limitHwid <= 2147483647 && (!restricted || hostIds.length > 0)
  const maySave = latest && edit && valid && !conflict && !save.isPending

  return <form className="space-y-3" onSubmit={(event) => {
    event.preventDefault()
    if (maySave && edit) save.mutate({ policy: draft, revision: edit.revision })
  }}>
    <label className="flex items-center gap-2">
      <input type="checkbox" checked={enabled} disabled={save.isPending} onChange={(event) => update({ enabled: event.target.checked })} />
      {t("clients.enabled")}
    </label>
    <div className="grid gap-3 sm:grid-cols-2">
      <Line id="xray-client-policy-group" caption={t("xrayClient.group")} value={group} onChange={(group) => update({ group })} disabled={save.isPending} />
      <div>
        <label className={label} htmlFor="xray-client-policy-expiry">{t("xrayClient.expiry")}</label>
        <input id="xray-client-policy-expiry" type="datetime-local" step="0.001" className={"mt-1 " + field}
          value={expiry} disabled={save.isPending || keepRelative}
          onChange={(event) => update({ term: { expiry: event.target.value, keepRelative: false } })} />
        {policy.expiryTime < 0 && <label className="flex items-center gap-2">
          <input type="checkbox" checked={keepRelative} disabled={save.isPending}
            onChange={(event) => update({ term: { expiry: "", keepRelative: event.target.checked } })} />
          {t("xrayClient.relativeExpiry")}
        </label>}
      </div>
      <Line id="xray-client-policy-quota" caption={t("xrayClient.quota")} value={limit} onChange={(limit) => update({ limit })} disabled={save.isPending} />
      <Line id="xray-client-policy-ip" caption={t("xrayClient.ipLimit")} value={ipLimit} onChange={(ipLimit) => update({ ipLimit })} disabled={save.isPending} />
      <Line id="xray-client-policy-hwid" caption={t("xrayClient.hwidLimit")} value={hwidLimit} onChange={(hwidLimit) => update({ hwidLimit })} disabled={save.isPending} />
    </div>
    {choices.length > 0 && <fieldset className="space-y-2" disabled={save.isPending}>
      <label className="flex items-center gap-2">
        <input type="checkbox" checked={restricted} onChange={(event) => update({ selection: { hostIds, restricted: event.target.checked } })} />
        {t("xrayClient.limitHosts")}
      </label>
      {restricted && <div className="grid gap-2 pl-5 sm:grid-cols-2">
        {choices.map((host) => <label key={host.id} className="flex min-w-0 items-center gap-2">
          <input type="checkbox" checked={hostIds.includes(host.id)} onChange={(event) =>
            update({ selection: { restricted, hostIds: event.target.checked ? [...hostIds, host.id] : hostIds.filter((id) => id !== host.id) } })} />
          <span className="wrap-anywhere">{host.name || host.id}</span>
        </label>)}
      </div>}
    </fieldset>}
    {!latest ? <RequestProblem word="xray.error.unavailable" /> : conflict ? <div className="space-y-2" role="alert">
      <RequestProblem word="xrayClient.policyChanged" />
      {stale && edit ? <button type="button" className={secondary} disabled={save.isPending} onClick={() => {
        setEdit(policyEdit(latest, revision, edit.changes))
        save.reset()
      }}>{t("xrayClient.updateDraft")}</button> :
        <button type="button" className={secondary} onClick={() => void refresh()}>{t("xrayClient.refresh")}</button>}
    </div> : edit && save.error && <RequestProblem error={save.error} />}
    <button type="submit" className={secondary} disabled={!maySave}>{t("clients.save")}</button>
  </form>
}

function localDate(timestamp: number) {
  if (timestamp <= 0) return ""
  const date = new Date(timestamp)
  const local = new Date(timestamp - date.getTimezoneOffset() * 60000)
  return local.toISOString().slice(0, 23)
}
