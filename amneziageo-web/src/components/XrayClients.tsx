import { useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { v4 } from "uuid"
import { Link, useSearchParams } from "react-router-dom"
import { reason } from "@/api/auth"
import {
  importXrayAccount, issueXrayConfiguration, listXrayAccounts, listXrayImportCandidates,
  readXrayAccount, revokeXrayConfiguration, saveXrayPolicy, saveXraySubscription,
} from "@/api/xrayClients"
import type { XrayAccountDetails, XrayConfiguration, XrayPolicy } from "@/api/xrayClients"
import { useXrayInterfaces } from "@/api/xrayInterfaces"
import type { XrayInterface } from "@/api/xrayInterfaces"
import { Dialog } from "@/components/Dialog"
import { Line } from "@/components/fields"
import { RequestProblem } from "@/components/RequestProblem"
import { card, danger, field, label, primary, secondary } from "@/components/styles"
import { XrayExportQr, XrayLinkQr } from "@/components/XrayConfigurations"
import { bytes } from "@/format"
import { useText } from "@/i18n"

export function XrayClients() {
  const t = useText()
  const cache = useQueryClient()
  const [params, setParams] = useSearchParams()
  const selected = params.get("id") ?? ""
  const select = (id: string) => setParams(id ? { id } : {})
  const [dialog, setDialog] = useState<"create" | "import" | null>(null)
  const accounts = useQuery({
    queryKey: ["xray", "accounts"],
    queryFn: ({ signal }) => listXrayAccounts(signal),
  })
  const inventory = useXrayInterfaces()
  const interfaces = (inventory.data?.items ?? []).filter((row) => row.mode === "managed" && row.inboundId !== null && !row.pendingAction)
  const details = useQuery({
    queryKey: ["xray", "account", selected],
    queryFn: ({ signal }) => readXrayAccount(selected, signal),
    enabled: selected.length > 0,
    retry: false,
    gcTime: 0,
  })
  const refresh = async () => { await cache.invalidateQueries({ queryKey: ["xray"] }) }

  return <section className="mt-4 space-y-4">
    <div className={"space-y-3 p-4 " + card}>
      <div className="flex flex-wrap gap-2">
        <button type="button" className={primary} disabled={interfaces.length === 0} onClick={() => setDialog("create")}>{t("xrayClient.create")}</button>
        <button type="button" className={secondary} disabled={interfaces.length === 0} onClick={() => setDialog("import")}>{t("xrayClient.import")}</button>
        <button type="button" className={secondary} onClick={() => void refresh()} disabled={accounts.isFetching || details.isFetching}>
          {t("xrayClient.refresh")}
        </button>
      </div>
      {(accounts.isPending || details.isFetching) && <div role="status">{t("clients.loading")}</div>}
      {accounts.error && <RequestProblem error={accounts.error} />}
      {inventory.error && <RequestProblem error={inventory.error} />}
      {inventory.data?.problem && <RequestProblem word={reason(inventory.data.problem)} />}
      {inventory.isSuccess && !inventory.data.problem && interfaces.length === 0 &&
        <Link className={secondary} to="/interfaces">{t("xrayClient.noInbounds")}</Link>}
      <label className={label} htmlFor="xray-account">{t("xrayClient.select")}</label>
      <select id="xray-account" className={field} value={selected} onChange={(event) => select(event.target.value)}>
        <option value="">{t("xrayClient.select")}</option>
        {(accounts.data ?? []).map((account) => <option key={account.id} value={account.id}>{account.name}</option>)}
      </select>
    </div>
    {details.error && <RequestProblem error={details.error} />}
    {details.data && <Account key={details.data.id} account={details.data} interfaces={interfaces} refresh={refresh} />}
    {dialog && <AccountDialog mode={dialog} interfaces={interfaces} close={() => setDialog(null)}
      saved={async (id) => { select(id); setDialog(null); await refresh() }} refresh={refresh} />}
  </section>
}

function AccountDialog({ mode, interfaces, close, saved, refresh }: {
  mode: "create" | "import"; interfaces: XrayInterface[]; close: () => void
  saved: (id: string) => Promise<void>; refresh: () => Promise<void>
}) {
  const t = useText()
  const [id] = useState(() => v4())
  const [inbound, setInbound] = useState(interfaces[0]?.id ?? "")
  const [email, setEmail] = useState("")
  const [name, setName] = useState("")
  const [subscription, setSubscription] = useState("")
  const candidates = useQuery({
    queryKey: ["xray", "import", inbound],
    queryFn: ({ signal }) => listXrayImportCandidates(inbound, signal),
    enabled: mode === "import" && inbound.length > 0,
    retry: false,
    gcTime: 0,
  })
  const mutation = useMutation({
    mutationFn: async () => {
      if (mode === "import") {
        return (await importXrayAccount(inbound, email)).id
      }

      await issueXrayConfiguration(inbound, { id, name: name.trim(), subscriptionId: subscription.trim() || undefined })
      return id
    },
    onSuccess: saved,
    onError: refresh,
  })
  const title = t(mode === "create" ? "xrayClient.create" : "xrayClient.import")
  const valid = inbound.length > 0 && (mode === "create" ? name.trim().length > 0 : (candidates.data ?? []).includes(email))
  const cancel = () => { if (!mutation.isPending) close() }

  return <Dialog title={title} onClose={cancel} actions={<div className="grid w-full gap-2 min-[450px]:grid-cols-2 min-[450px]:auto-rows-fr">
    <button type="button" className={secondary} disabled={mutation.isPending} onClick={cancel}>{t("configs.cancel")}</button>
    <button type="submit" form="xray-account-dialog" className={primary} disabled={!valid || mutation.isPending}>{title}</button>
  </div>}>
    <form id="xray-account-dialog" className="space-y-3" onSubmit={(event) => {
      event.preventDefault()
      if (valid && !mutation.isPending) mutation.mutate()
    }}>
      <InboundPicker id="xray-account-inbound" value={inbound} rows={interfaces} disabled={mutation.isPending}
        select={(value) => { setInbound(value); setEmail("") }} />
      {mode === "create" ? <>
        <Line id="xray-account-name" caption={t("clients.name")} value={name} onChange={setName} disabled={mutation.isPending} />
        <Line id="xray-account-subscription" caption={t("xrayInterface.subscriptionId")} value={subscription} password
          placeholder={t("xrayInterface.newSubscription")} onChange={setSubscription} disabled={mutation.isPending} />
      </> : <>
        <label className={label} htmlFor="xray-import-email">{t("xrayClient.providerName")}</label>
        <select id="xray-import-email" className={field} value={email} onChange={(event) => setEmail(event.target.value)}
          disabled={candidates.isFetching || mutation.isPending}>
          <option value="">{t(candidates.isFetching ? "clients.loading" : "xrayClient.select")}</option>
          {(candidates.data ?? []).map((candidate) => <option key={candidate} value={candidate}>{candidate}</option>)}
        </select>
        {candidates.error && <RequestProblem error={candidates.error} />}
      </>}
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
  const available = interfaces.filter((row) => !account.configurations.some((variant) => variant.interfaceId === row.id))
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
        <span>{t("xrayClient.upload")}: {bytes(t, account.traffic.upload)}</span>
        <span>{t("xrayClient.download")}: {bytes(t, account.traffic.download)}</span>
      </div>}
      {account.policy && <Policy key={JSON.stringify(account.policy)} id={account.id} policy={account.policy} refresh={refresh} />}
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
      {configuration && <Binding key={configuration.id} configuration={configuration} refresh={refresh} />}
    </section>
    <Subscription key={account.subscriptionId} account={account} refresh={refresh} />
  </div>
}

function Binding({ configuration, refresh }: { configuration: XrayConfiguration; refresh: () => Promise<void> }) {
  const t = useText()
  const [confirm, setConfirm] = useState(false)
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
  const title = t("xrayInterface.revoke")

  return <>
    <div className="flex flex-wrap items-center gap-2">
      {!configuration.ready && <>
        <span>{t("xrayInterface.pending")}</span>
        <button type="button" className={secondary} onClick={() => retry.mutate()} disabled={retry.isPending}>{t("xrayInterface.retry")}</button>
      </>}
      <button type="button" className={danger} onClick={() => setConfirm(true)} disabled={retry.isPending}>{title}</button>
    </div>
    {retry.error && <RequestProblem error={retry.error} />}
    {confirm && <Dialog title={title} onClose={close} actions={<div className="grid w-full gap-2 min-[450px]:grid-cols-2 min-[450px]:auto-rows-fr">
      <button type="button" className={secondary} onClick={close} disabled={remove.isPending}>{t("configs.cancel")}</button>
      <button type="button" className={danger} onClick={() => remove.mutate()} disabled={remove.isPending}>{title}</button>
    </div>}>
      <p>{configuration.interfaceName}</p>
      {remove.error && <RequestProblem error={remove.error} />}
    </Dialog>}
    {configuration.ready && configuration.links.length === 0 && <RequestProblem word="xrayInterface.configurationUnavailable" />}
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
    {account.subscription && <XrayExportQr caption={t("clients.qrSubscription")} value={account.subscription} tail="subscription" />}
    {account.mixedSubscription && <XrayExportQr caption={t("xrayClient.mixedSubscription")} value={account.mixedSubscription} tail="mixed-subscription" />}
  </section>
}

function Policy({ id, policy, refresh }: { id: string; policy: XrayPolicy; refresh: () => Promise<void> }) {
  const t = useText()
  const [enabled, setEnabled] = useState(policy.enabled)
  const [group, setGroup] = useState(policy.group)
  const [expiry, setExpiry] = useState(() => localDate(policy.expiryTime))
  const [keepRelative, setKeepRelative] = useState(policy.expiryTime < 0)
  const [limit, setLimit] = useState(String(policy.trafficLimit))
  const [ipLimit, setIpLimit] = useState(String(policy.ipLimit))
  const timestamp = expiry ? Date.parse(expiry) : keepRelative ? policy.expiryTime : 0
  const draft = { enabled, group: group.trim(), expiryTime: timestamp, trafficLimit: Number(limit), ipLimit: Number(ipLimit) }
  const valid = Number.isFinite(timestamp) && /^\d+$/.test(limit) && Number.isSafeInteger(draft.trafficLimit)
    && /^\d+$/.test(ipLimit) && draft.ipLimit <= 2147483647 && group.trim().length <= 64
  const save = useMutation({ mutationFn: () => saveXrayPolicy(id, draft), onSettled: refresh })
  const changed = Object.entries(draft).some(([field, value]) => policy[field as keyof XrayPolicy] !== value)

  return <form className="space-y-3" onSubmit={(event) => {
    event.preventDefault()
    if (valid && changed && !save.isPending) save.mutate()
  }}>
    <label className="flex items-center gap-2">
      <input type="checkbox" checked={enabled} disabled={save.isPending} onChange={(event) => setEnabled(event.target.checked)} />
      {t("clients.enabled")}
    </label>
    <div className="grid gap-3 sm:grid-cols-2">
      <Line id="xray-client-policy-group" caption={t("xrayClient.group")} value={group} onChange={setGroup} disabled={save.isPending} />
      <div>
        <label className={label} htmlFor="xray-client-policy-expiry">{t("xrayClient.expiry")}</label>
        <input id="xray-client-policy-expiry" type="datetime-local" step="0.001" className={"mt-1 " + field}
          value={expiry} disabled={save.isPending || keepRelative} onChange={(event) => setExpiry(event.target.value)} />
        {policy.expiryTime < 0 && <label className="flex items-center gap-2">
          <input type="checkbox" checked={keepRelative} disabled={save.isPending} onChange={(event) => setKeepRelative(event.target.checked)} />
          {t("xrayClient.relativeExpiry")}
        </label>}
      </div>
      <Line id="xray-client-policy-quota" caption={t("xrayClient.quota")} value={limit} onChange={setLimit} disabled={save.isPending} />
      <Line id="xray-client-policy-ip" caption={t("xrayClient.ipLimit")} value={ipLimit} onChange={setIpLimit} disabled={save.isPending} />
    </div>
    {save.error && <RequestProblem error={save.error} />}
    <button type="submit" className={secondary} disabled={save.isPending || !valid || !changed}>{t("clients.save")}</button>
  </form>
}

function localDate(timestamp: number) {
  if (timestamp <= 0) return ""
  const date = new Date(timestamp)
  const local = new Date(timestamp - date.getTimezoneOffset() * 60000)
  return local.toISOString().slice(0, 23)
}
