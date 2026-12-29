import { useState } from "react"
import { useNavigate } from "react-router-dom"
import { complaintCode } from "@/api/auth"
import { useDirectory } from "@/api/personal"
import type { Owner } from "@/api/personal"
import { useAdoptionPreview, useApplyAdoption, useCandidates } from "@/api/personalAdoption"
import type { Adoption, AdoptionPreview, Candidate, Source } from "@/api/personalAdoption"
import { adoptionDraft, filterCandidates, groupCandidates, initialSelection, sourceKey } from "@/components/adoption"
import type { CandidateGroup, Destination } from "@/components/adoption"
import { Dialog } from "@/components/Dialog"
import { Find } from "@/components/fields"
import { Protocol } from "@/components/PersonalParts"
import { RequestProblem } from "@/components/RequestProblem"
import { card, field, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"

interface Entry {
  ownerId?: string
  deviceId?: string
  initial?: Source[]
  close: () => void
}

const buttons = "grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2"

export function AdoptionDialog(props: Entry) {
  const t = useText()
  const directory = useDirectory()
  const candidates = useCandidates()
  const [revision, setRevision] = useState(0)
  const [loading, setLoading] = useState(false)
  const error = directory.error ?? candidates.error
  const busy = loading || candidates.isFetching || directory.isFetching

  async function reload() {
    setLoading(true)
    try {
      await Promise.all([directory.refetch(), candidates.refetch()])
      setRevision((value) => value + 1)
    } finally {
      setLoading(false)
    }
  }

  if (!error && directory.data && candidates.data && !loading) {
    return <AdoptionEditor key={revision} {...props} owners={directory.data.owners} candidates={candidates.data}
      reload={() => void reload()} />
  }

  return <Dialog wide title={t("adoption.action")} onClose={props.close} actions={
    <div className={buttons}>
      <button type="button" className={secondary} onClick={props.close}>{t("action.cancel")}</button>
      <button type="button" className={primary} onClick={() => void reload()} disabled={busy}>{t("personal.reload")}</button>
    </div>
  }>
    {error ? <div role="alert" className="text-alarm"><RequestProblem error={error} /></div>
      : <div role="status">{t("page.loading")}</div>}
  </Dialog>
}

function AdoptionEditor({ ownerId = "", deviceId = "", initial = [], owners, candidates, close, reload }: Entry & {
  owners: Owner[]; candidates: Candidate[]; reload: () => void
}) {
  const t = useText()
  const [groups] = useState(() => groupCandidates(candidates))
  const [choice, setChoice] = useState(() => initialSelection(groups, initial))
  const [search, setSearch] = useState("")
  const [destination, setDestination] = useState<Destination>({ ownerId, deviceId, ownerName: "", deviceName: "" })
  const [review, setReview] = useState<Adoption | null>(null)
  const draft = adoptionDraft(owners, destination, groups, choice.selected)
  const shown = filterCandidates(groups, search)
  const count = groups.reduce((sum, group) => choice.selected.has(group.key) ? sum + group.profiles.length : sum, 0)
  const owner = owners.find((entry) => entry.id === destination.ownerId)
  const atLimit = owner && owner.deviceLimit > 0 && destination.deviceId === "new" &&
    owner.devices.filter((entry) => entry.allowed && !entry.revoked).length >= owner.deviceLimit

  function toggle(key: string) {
    const selected = new Set(choice.selected)
    if (!selected.delete(key)) selected.add(key)
    setChoice({ selected, missing: false })
  }

  if (review) {
    return <AdoptionReview draft={review} back={() => setReview(null)} close={close} reload={reload} />
  }

  return <Dialog wide title={t("adoption.action")} onClose={close} actions={
    <div className={buttons}>
      <button type="button" className={secondary} onClick={close}>{t("action.cancel")}</button>
      <button type="button" className={primary} disabled={!draft || choice.missing || !!atLimit}
        onClick={() => setReview(draft)}>{t("personal.review")}</button>
    </div>
  }>
    <div className="space-y-3">
      <DestinationFields owners={owners} current={owner} value={destination} change={setDestination} />
      {atLimit && <p role="alert" className="text-warn">{t("personal.atLimit")}</p>}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="font-medium">{t("personal.selected", { count, total: candidates.length })}</h3>
        <Find value={search} onChange={setSearch} className="w-full sm:w-64" />
      </div>
      {choice.missing && <p role="alert" className="text-alarm">{t("adoption.missing")}</p>}
      <div className={`divide-y divide-line ${card}`}>
        {shown.map((group) => <SourceChoice key={group.key} group={group} selected={choice.selected.has(group.key)}
          toggle={() => toggle(group.key)} />)}
        {!shown.length && <div className="p-3 text-muted">{t("personal.noProfiles")}</div>}
      </div>
    </div>
  </Dialog>
}

function DestinationFields({ owners, current, value, change }: {
  owners: Owner[]; current?: Owner; value: Destination; change: (value: Destination) => void
}) {
  const t = useText()
  return <div className="grid gap-3 sm:grid-cols-2">
    <div className="space-y-2">
      <label className={label}>
        {t("access.client")}
        <select className={`mt-1 ${field}`} value={value.ownerId} onChange={(event) => {
          const ownerId = event.target.value
          change({ ownerId, ownerName: "", deviceId: ownerId === "new" ? "new" : "", deviceName: "" })
        }}>
          <option value="" disabled>{t("adoption.selectOwner")}</option>
          <option value="new">{t("clients.newTitle")}</option>
          {owners.map((owner) => <option key={owner.id} value={owner.id} disabled={!owner.enabled}>
            {owner.name} · {owner.id}
          </option>)}
        </select>
      </label>
      {value.ownerId === "new" && <label className={label}>
        {t("adoption.ownerName")}
        <input required className={`mt-1 ${field}`} value={value.ownerName} maxLength={128}
          onChange={(event) => change({ ...value, ownerName: event.target.value })} />
      </label>}
    </div>
    <div className="space-y-2">
      <label className={label}>
        {t("adoption.device")}
        <select className={`mt-1 ${field}`} value={value.deviceId} disabled={!current}
          onChange={(event) => change({ ...value, deviceId: event.target.value, deviceName: "" })}>
          <option value="" disabled>{t("adoption.selectDevice")}</option>
          <option value="new">{t("adoption.newDevice")}</option>
          {current?.devices.map((device) => <option key={device.id} value={device.id} disabled={device.revoked || !device.allowed}>
            {device.name} · {device.id}
          </option>)}
        </select>
      </label>
      {value.deviceId === "new" && <label className={label}>
        {t("adoption.deviceName")}
        <input required className={`mt-1 ${field}`} value={value.deviceName} maxLength={128}
          onChange={(event) => change({ ...value, deviceName: event.target.value })} />
      </label>}
    </div>
  </div>
}

function SourceChoice({ group, selected, toggle }: {
  group: CandidateGroup; selected: boolean; toggle: () => void
}) {
  const t = useText()
  return <label className="flex items-start gap-3 p-3 hover:bg-hover">
    <input type="checkbox" className="mt-1 size-4 shrink-0 accent-brand" checked={selected} disabled={!!group.conflict && !selected} onChange={toggle} />
    <span className="min-w-0 grow space-y-2 wrap-anywhere">
      {group.profiles.map((profile) => <span key={sourceKey(profile)} className="block">
        <span className="font-medium">{profile.name}</span>
        <span className="block text-xs text-muted">{profile.server} · {profile.interfaceName} · {profile.id}</span>
      </span>)}
      {group.conflict && <span className="block text-xs text-warn">{t(`adoption.error.${group.conflict}`)}</span>}
    </span>
    <Protocol protocol={group.profiles[0].protocol} count={group.profiles.length > 1 ? group.profiles.length : undefined} />
  </label>
}

function AdoptionReview({ draft, back, close, reload }: {
  draft: Adoption; back: () => void; close: () => void; reload: () => void
}) {
  const t = useText()
  const navigate = useNavigate()
  const preview = useAdoptionPreview(draft)
  const apply = useApplyAdoption()
  const error = preview.error ?? apply.error
  const busy = apply.isPending || preview.isFetching
  const code = complaintCode(error)
  const changed = code === "personal-stale" || code === "personal-changed" || code === "personal-missing"
  const cancel = () => { if (!apply.isPending) close() }

  function confirm() {
    const confirmation = preview.data?.confirmation
    if (!confirmation || busy || error) return
    apply.mutate({ draft, confirmation }, {
      onSuccess: ({ ownerId, deviceId }) => {
        close()
        navigate(`/clients/personal/${ownerId}/devices#${deviceId}`)
      },
    })
  }

  return <Dialog wide title={t("personal.review")} onClose={cancel} actions={
    <div className="grid w-full auto-rows-fr gap-2 min-[540px]:grid-cols-3">
      <button type="button" className={secondary} disabled={apply.isPending} onClick={cancel}>{t("action.cancel")}</button>
      <button type="button" className={secondary} disabled={apply.isPending} onClick={back}>{t("adoption.back")}</button>
      {changed ? <button type="button" className={primary} disabled={busy} onClick={reload}>{t("personal.reload")}</button>
        : <button type="button" className={primary} disabled={busy || !preview.data?.confirmation || !!error} onClick={confirm}>
          {t(apply.isPending ? "clients.busy" : "personal.apply")}
        </button>}
    </div>
  }>
    {error ? <div role="alert" className="text-alarm">
      {changed ? t("personal.changed") : <RequestProblem error={error} />}
    </div> : preview.data ? <AssignmentImpact plan={preview.data} draft={draft} />
      : <div role="status">{t("page.loading")}</div>}
  </Dialog>
}

export function AssignmentImpact({ plan, draft }: { plan: AdoptionPreview; draft: Adoption }) {
  const t = useText()
  return <div className="space-y-3">
    <div className="space-y-1 wrap-anywhere">
      <p>{t("ownerId" in draft ? "access.client" : "clients.newTitle")} · <strong>{plan.ownerName}</strong>
        {"ownerId" in draft && <span className="text-xs text-muted"> · {draft.ownerId}</span>}
      </p>
      <p>{t("deviceId" in draft ? "adoption.device" : "adoption.newDevice")} · <strong>{plan.deviceName}</strong>
        {"deviceId" in draft && <span className="text-xs text-muted"> · {draft.deviceId}</span>}
      </p>
    </div>
    <h3 className="font-medium">{t("personal.profiles")} · {plan.profiles.length}</h3>
    <div className={`divide-y divide-line ${card}`}>
      {plan.profiles.map((profile) => <div key={sourceKey(profile)} className="space-y-1 p-3 wrap-anywhere">
        <div className="flex justify-between gap-2">
          <strong className="font-medium">{profile.name}</strong>
          <Protocol protocol={profile.protocol} />
        </div>
        <p className="text-xs text-muted">{profile.server} · {profile.interfaceName} · {profile.id}</p>
        <p>{t(`adoption.access.${profile.access}`)} · {t(`adoption.link.${profile.linkEffect}`)}</p>
        <p>{t(`adoption.history.${profile.history}`)}</p>
      </div>)}
    </div>
    {plan.restartXray && <p className="font-medium">{t("adoption.restartXray")}</p>}
    {!!plan.automatic?.length && <>
      <h3 className="font-medium">{t("adoption.automatic")}</h3>
      <div className={`divide-y divide-line ${card}`}>
        {plan.automatic.map((item, index) => <div key={index} className="flex justify-between gap-2 p-3 wrap-anywhere">
          <span>{item.server} · {item.interfaceName}</span>
          <Protocol protocol={item.protocol} />
        </div>)}
      </div>
    </>}
  </div>
}
