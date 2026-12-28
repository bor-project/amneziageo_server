import { useEffect, useRef, useState } from "react"
import { Link } from "react-router-dom"
import { useInstallation } from "@/api/components"
import { copyInvitation, useRetryProfiles } from "@/api/personal"
import type { Device, Directory, Draft, Owner } from "@/api/personal"
import { scopes } from "@/api/scopes"
import { Knob } from "@/components/fields"
import { deviceStatus, ownerDraft, pending, queuedProfiles, targetKey } from "@/components/personal"
import { Priority, ProfileRow, ProfileStatus, TemplateName, Visit } from "@/components/PersonalParts"
import { PersonalReview } from "@/components/PersonalReview"
import { RequestProblem } from "@/components/RequestProblem"
import { card, primary, secondary, tool, toolRisky } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { useSpot } from "@/store/spots"

const group = `${card} divide-y divide-line overflow-hidden text-sm`
const line = "flex flex-wrap items-center justify-between gap-2 px-4 py-3.5"
const muted = "px-4 py-3.5 text-muted"

export function OwnerDetails({ view, data, owner, may, reload }: {
  view: "owner" | "subscription" | "devices"
  data: Directory
  owner: Owner
  may: boolean
  reload: () => Promise<void>
}) {
  const t = useText()
  const back = useSpot("/clients")
  const [draft, setDraft] = useState<Draft | null>(null)
  const template = data.templates.find((entry) => entry.id === owner.templateId)
  const path = `/clients/personal/${owner.id}`
  const profileCount = owner.effective.length
  const devices = owner.devices.filter((one) => one.allowed && !one.revoked).length
  const limit = owner.deviceLimit
  const modified = owner.included.length + owner.excluded.length > 0
  const deviceList = <Visit to={path + "/devices"} title={t("personal.devices")}>
    {limit > 0 ? t("clients.usedOf", { used: devices, limit }) : devices}
  </Visit>

  return <>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <Link to={view === "owner" ? back : path} className="min-w-0 text-sm wrap-anywhere text-brand-ink hover:underline">
        ‹ {view === "owner" ? t("nav.clients") : owner.name}
      </Link>
      {view === "owner" && may && <Link to={path + "/edit"} className={tool}>{t("personal.change")}</Link>}
    </div>
    {view === "owner" && <>
      <section className={group}>
        <div className={line}>
          <span className="font-medium">{t("personal.access")}</span>
          <Knob value={owner.enabled} title={t("personal.access")} disabled={!may}
            onChange={(enabled) => setDraft({ ...ownerDraft(owner), enabled })} />
        </div>
        {template && <Visit title={t("clients.template")} to={`/clients/templates/${owner.templateId ?? "default"}/interfaces`}>
          <TemplateName template={template} />
        </Visit>}
        <Visit title={t("personal.profiles")} detail={t(modified ? "personal.custom" : "personal.inherited")}
          to={path + (may ? "/edit" : "/subscription")}>{profileCount} · {t("personal.show")}</Visit>
        <Visit title={t("clients.subscription")} detail={owner.title} to={path + "/subscription"}>
          {t(owner.published ? "personal.show" : "personal.paused")}
        </Visit>
        {deviceList}
        <Visit title={t("traffic.title")} to={path + "/traffic"}>{t("personal.show")}</Visit>
        <div className={line}><span>{t("personal.limit")}</span><span>{limit || t("personal.unlimited")}</span></div>
      </section>
      <section className={group}>
        <h2 className={`${line} font-semibold`}>{t("personal.deviceStatus")}</h2>
        {owner.devices.map((item) => <Visit key={item.id} title={item.name} to={path + "/devices#" + item.id}>
          <DeviceStatus item={item} />
        </Visit>)}
        {!owner.devices.length && <p className={muted}>{t("personal.noDevices")}</p>}
      </section>
    </>}
    {view === "subscription" && <>
      <section className={group}>
        <div className={line}>
          <span className="font-medium">{t("personal.published")}</span>
          <Knob value={owner.published} title={t("personal.published")} disabled={!may}
            onChange={(published) => setDraft({ ...ownerDraft(owner), published })} />
        </div>
        <div className={line}><span>{t("clients.name")}</span><strong className="min-w-0 wrap-anywhere">{owner.title}</strong></div>
        {may && owner.published && owner.enabled && <Invitation ownerId={owner.id} />}
        {deviceList}
      </section>
      <section className={group}>
        <h2 className={`${line} font-semibold`}>{t("personal.result")}</h2>
        {owner.effective.map((choice) => <ProfileRow key={targetKey(choice)} item={choice} interfaces={data.interfaces}>
          <Priority value={choice.priority} />
        </ProfileRow>)}
        {!profileCount && <p className={muted}>{t("personal.noProfiles")}</p>}
      </section>
    </>}
    {view === "devices" && <Devices owner={owner} data={data} may={may} change={setDraft} />}
    {may && draft && <PersonalReview draft={draft} close={() => setDraft(null)}
      saved={() => setDraft(null)} reload={reload} />}
  </>
}

function Invitation({ ownerId }: { ownerId: string }) {
  const t = useText()
  const [result, setResult] = useState<"copied" | "failed" | "pending" | null>(null)
  const [error, setError] = useState<unknown>(null)
  const active = useRef<AbortController | null>(null)
  const mayConfigure = holds(useAppSelector((state) => state.auth.user), scopes.manageAccess)
  const server = useInstallation()

  useEffect(() => () => active.current?.abort(), [])

  async function copy() {
    active.current?.abort()
    const request = new AbortController()
    active.current = request
    setResult("pending")
    setError(null)
    try {
      const copied = await copyInvitation(ownerId, request.signal)
      if (!request.signal.aborted) setResult(copied ? "copied" : "failed")
    } catch (failure) {
      if (!request.signal.aborted) {
        setError(failure)
        setResult(null)
      }
    }
  }

  return <div className={line}>
    <span>{t("personal.link")}</span>
    <button type="button" className={primary} onClick={() => void copy()} disabled={result === "pending"}>
      {t("personal.copy")}
    </button>
    {result === "copied" && <div role="status" className="w-full text-good">{t("personal.copied")}</div>}
    {result === "failed" && <div role="alert" className="w-full text-alarm">{t("personal.copyFailed")}</div>}
    {!!error && <div className="w-full space-y-2">
      <div role="alert" className="text-alarm"><RequestProblem error={error} /></div>
      {mayConfigure && server.installed("subscriptions") &&
        <Link className="text-brand-ink hover:underline" to="/subscriptions">{t("components.subscriptions")} ›</Link>}
    </div>}
  </div>
}

function DeviceStatus({ item }: { item: Device }) {
  const t = useText()
  const status = deviceStatus(item)
  const color = status === "revoked" ? "text-alarm" : status === "updated" ? "text-good" : "text-warn"
  return <span className={color}>{t(`personal.${status}`, { version: item.appliedRevision })}</span>
}

function Devices({ data, owner, may, change }: {
  data: Directory; owner: Owner; may: boolean; change: (draft: Draft) => void
}) {
  const t = useText()
  const language = useLanguage()

  function decide(deviceId: string, allowed: boolean) {
    change({ kind: "device", ownerId: owner.id, stamp: owner.stamp, deviceId, allowed })
  }

  return <>
    {owner.devices.map((device) => (
      <section key={device.id} id={device.id} className={`${group} scroll-mt-24`}>
        <div className={line}>
          <div className="min-w-0 space-y-1 wrap-anywhere">
            <h2 className="font-semibold">{device.name}</h2>
            <DeviceStatus item={device} />
            <p className="text-xs text-muted">{t("personal.installation")} · {device.id}</p>
            {device.lastSeenUtc && <p className="text-xs text-muted">
              {t("personal.lastSeen")} · {new Date(device.lastSeenUtc).toLocaleString(language)}
            </p>}
            <p className="flex flex-wrap gap-x-3 text-xs text-muted">
              <span>{t("personal.publishedVersion")} · {device.publishedRevision || "—"}</span>
              <span>{t("personal.appliedVersion")} · {device.appliedRevision || "—"}</span>
            </p>
          </div>
          {may && <div className="flex flex-wrap gap-2">
            {(!device.allowed || device.revoked) &&
              <button type="button" className={tool} disabled={!owner.enabled} onClick={() => decide(device.id, true)}>{t("personal.allow")}</button>}
            {!device.revoked &&
              <button type="button" className={toolRisky} onClick={() => decide(device.id, false)}>{t("personal.revoke")}</button>}
          </div>}
        </div>
        {device.profiles.map((profile) => <ProfileRow key={profile.id} item={profile} interfaces={data.interfaces}>
          <ProfileStatus profile={profile} />
        </ProfileRow>)}
      </section>
    ))}
    {!owner.devices.length && <div className={`${card} ${muted}`}>{t("personal.noDevices")}</div>}
    {owner.devices.some((one) => one.profiles.some(pending)) &&
      <Link to="/clients/queue" className="inline-block text-sm text-brand-ink hover:underline">{t("personal.queue")} ›</Link>}
  </>
}

export function ProfileQueue({ data, may }: { data: Directory; may: boolean }) {
  const t = useText()
  const retry = useRetryProfiles()
  const back = useSpot("/clients")
  const items = queuedProfiles(data)
  const owners = new Set(items.map((one) => one.owner))

  return <>
    <Link to={back} className="inline-block text-sm text-brand-ink hover:underline">‹ {t("nav.clients")}</Link>
    {owners.size === 0 && <p className={`${card} ${muted}`}>{t("personal.noPending")}</p>}
    {retry.error && <div role="alert" className="text-sm text-alarm"><RequestProblem error={retry.error} /></div>}
    {[...owners].map((owner) => {
      const jobs = items.filter((row) => row.owner === owner)
      return <section key={owner.id} className={group}>
        <div className={line}>
          <Link className="min-w-0 font-semibold wrap-anywhere text-brand-ink hover:underline"
            to={`/clients/personal/${owner.id}/devices`}>{owner.name} · {jobs.length} ›</Link>
          {may && <button type="button" className={secondary} disabled={retry.isPending}
            aria-busy={retry.isPending && retry.variables === owner.id}
            onClick={() => retry.mutate(owner.id)}>{t("personal.retry")}</button>}
        </div>
        {jobs.map(({ device, profile }) => <div key={profile.id}>
          <p className="px-4 pt-3 font-medium wrap-anywhere">{device.name}</p>
          <ProfileRow item={profile} interfaces={data.interfaces}><ProfileStatus profile={profile} /></ProfileRow>
        </div>)}
      </section>
    })}
  </>
}
