import { ProfileSettingsButton } from "@/components/ProfileSettingsButton"
import { useId, useState } from "react"
import { useQuery } from "@tanstack/react-query"
import { Link } from "react-router-dom"
import { useInstallation } from "@/api/components"
import { readInvitation, useRetryProfiles } from "@/api/personal"
import type { Device, Directory, Draft, NamingTarget, Owner } from "@/api/personal"
import { scopes } from "@/api/scopes"
import { Flag, Knob, Pick } from "@/components/fields"
import { QrSheet } from "@/components/QrSheet"
import { draw } from "@/qr"
import { adoptedProfiles, deviceStatus, ownerDraft, pending, queuedProfiles, subscriptionTargets, targetKey } from "@/components/personal"
import { Priority, ProfileRow, ProfileStatus, TemplateName, Visit } from "@/components/PersonalParts"
import { AdoptionDialog } from "@/components/AdoptionDialog"
import { PersonalNameDialog } from "@/components/PersonalNameDialog"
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
  const adopted = adoptedProfiles(owner)
  const profileCount = subscriptionTargets(owner).length
  const devices = owner.devices.filter((one) => one.allowed && !one.revoked).length
  const limit = owner.deviceLimit
  const modified = adopted.length > 0 || owner.included.length + owner.excluded.length > 0
  const deviceList = <Visit to={path + "/devices"} title={t("personal.devices")}>
    {limit > 0 ? t("clients.usedOf", { used: devices, limit }) : devices}
  </Visit>

  return <>
    <div className="flex flex-wrap items-center justify-between gap-2">
      <Link to={view === "owner" ? back : path} className="min-w-0 text-sm wrap-anywhere text-brand-ink hover:underline">
        ‹ {view === "owner" ? t("nav.clients") : owner.name}
      </Link>
      {view !== "devices" && may && <Link to={path + "/edit"} className={tool}>{t("personal.change")}</Link>}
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
        <Visit title={t("personal.priorities")} detail={t(modified ? "personal.custom" : "personal.inherited")}
          to={path + (may ? "/edit" : "/subscription")}>{profileCount} · {t(may ? "personal.change" : "personal.show")}</Visit>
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
        {deviceList}
      </section>
      {(owner.effective.length > 0 || !adopted.length) && <section className={group}>
        <h2 className={`${line} font-semibold`}>{t("personal.result")}</h2>
        {owner.effective.map((choice) => <ProfileRow key={targetKey(choice)} item={choice} interfaces={data.interfaces}>
          <Priority value={choice.priority} />
        </ProfileRow>)}
        {!profileCount && <p className={muted}>{t("personal.noProfiles")}</p>}
      </section>}
      {adopted.length > 0 && <section className={group}>
        <h2 className={`${line} font-semibold`}>{t("adoption.assigned")}</h2>
        {adopted.map(({ profile, device }) => <ProfileRow key={profile.id} item={profile} name={profile.name} interfaces={data.interfaces}>
          <Priority value={profile.priority} />
          <Link to={path + "/devices#" + device.id} className="min-w-0 wrap-anywhere text-brand-ink hover:underline">{device.name} ›</Link>
        </ProfileRow>)}
      </section>}
    </>}
    {view === "devices" && <Devices owner={owner} data={data} may={may} change={setDraft} />}
    {may && draft && <PersonalReview draft={draft} close={() => setDraft(null)}
      saved={() => setDraft(null)} reload={reload} />}
  </>
}

function Invitation({ ownerId, device, protocols }: { ownerId: string; device: Device; protocols: string[] }) {
  const t = useText()
  const id = useId()
  const [open, setOpen] = useState(false)
  const [awg, setAwg] = useState(true)
  const [xray, setXray] = useState(true)
  const [format, setFormat] = useState<"native" | "happ" | "happ-json">("native")
  const [activate, setActivate] = useState(false)
  const availableAwg = protocols.includes("awg")
  const availableXray = protocols.includes("xray")
  const useAwg = availableAwg && (awg || !availableXray)
  const useXray = availableXray && (xray || !availableAwg)
  const target = useAwg && useXray ? "mixed" : useAwg ? "awg" : "xray"
  const exportFormat = target === "xray" ? format : "native"
  const routing = activate && exportFormat !== "native" ? "onadd" : "add"
  const caption = t("personal.link")
  const invitation = useQuery({
    queryKey: ["personal-invitation", ownerId, device.id, target, exportFormat, routing],
    queryFn: async ({ signal }) => {
      const url = await readInvitation(ownerId, device.id, target, exportFormat, routing, signal)
      const picture = await draw(url)
      signal.throwIfAborted()
      return { url, picture }
    },
    enabled: open && (availableAwg || availableXray),
    retry: false,
    staleTime: Infinity,
    gcTime: 0,
  })

  return <div className="space-y-3 px-4 py-3.5">
    <button type="button" className={primary} onClick={() => setOpen(!open)} aria-expanded={open}>
      {caption}
    </button>
    {open && <QrSheet caption={caption} text={invitation.data?.url ?? ""} picture={invitation.data?.picture ?? null}
      name={"device-" + target + ".png"} plain={false} t={t}
      warning={exportFormat === "native" ? undefined : t("personal.happLimits")}
      note={invitation.error ? <div role="alert" className="text-alarm">
        <RequestProblem error={invitation.error} /><SubscriptionSettings />
      </div> : invitation.data ? null : availableAwg || availableXray
        ? <span className="min-h-12" aria-busy="true" /> : t("clients.noSubscriptionProfiles")}>
      <div className="space-y-3 px-4 pt-4">
        <fieldset className="flex flex-wrap gap-x-5 gap-y-2" aria-label={caption}>
          {availableAwg && <Flag id={id + "-awg"} caption="AmneziaWG" value={useAwg}
            readOnly={useAwg && !useXray} onChange={setAwg} />}
          {availableXray && <Flag id={id + "-xray"} caption="Xray" value={useXray}
            readOnly={useXray && !useAwg} onChange={setXray} />}
        </fieldset>
        {target === "xray" && <Pick id={id + "-format"} caption={t("xrayClient.format")} value={format}
          onChange={(value) => setFormat(value as typeof format)}>
          <option value="native">AmneziaGeo</option>
          <option value="happ">Happ</option>
          <option value="happ-json">Happ JSON</option>
        </Pick>}
        {exportFormat !== "native" && <Flag id={id + "-activate"} caption={t("personal.happActivate")} value={activate}
          onChange={setActivate} />}
      </div>
    </QrSheet>}
  </div>
}

function SubscriptionSettings() {
  const t = useText()
  const mayConfigure = holds(useAppSelector((state) => state.auth.user), scopes.manageAccess)
  const server = useInstallation()
  if (!mayConfigure || !server.installed("subscriptions")) return null
  return <Link className="text-brand-ink hover:underline" to="/subscriptions">{t("components.subscriptions")} ›</Link>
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
  const [target, setTarget] = useState<NamingTarget | null>(null)
  const [assign, setAssign] = useState<string | null>(null)
  const identity = { ownerId: owner.id, stamp: owner.stamp }
  const count = owner.devices.filter((item) => item.allowed && !item.revoked).length
  const atLimit = owner.deviceLimit > 0 && count >= owner.deviceLimit

  function decide(deviceId: string, allowed: boolean) {
    change({ kind: "device", ownerId: owner.id, stamp: owner.stamp, deviceId, allowed })
  }

  return <>
    {may && <div className="flex flex-wrap gap-2">
      <button type="button" className={primary} disabled={atLimit || !owner.enabled}
        onClick={() => setTarget({ ...identity, kind: "new" })}>{t("personal.addDevice")}</button>
      <button type="button" className={secondary} disabled={!owner.enabled}
        onClick={() => setAssign("")}>{t("adoption.action")}</button>
      {atLimit && <p role="status" className="w-full text-sm text-warn">{t("personal.atLimit")}</p>}
    </div>}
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
            <button type="button" className={tool} aria-label={`${t("personal.renameDevice")} · ${device.name}`}
              onClick={() => setTarget({ ...identity, kind: "device", deviceId: device.id, name: device.name })}>
              {t("personal.rename")}
            </button>
            {device.allowed && !device.revoked && owner.enabled &&
              <button type="button" className={tool} onClick={() => setAssign(device.id)}>{t("adoption.action")}</button>}
            {(!device.allowed || device.revoked) &&
              <button type="button" className={tool} disabled={!owner.enabled} onClick={() => decide(device.id, true)}>{t("personal.allow")}</button>}
            {!device.revoked &&
              <button type="button" className={toolRisky} onClick={() => decide(device.id, false)}>{t("personal.revoke")}</button>}
          </div>}
        </div>
        {may && owner.enabled && owner.published && device.allowed && !device.revoked && device.invitable &&
          <Invitation ownerId={owner.id} device={device}
            protocols={[...owner.effective, ...device.profiles.filter((profile) => profile.allowed && !profile.retiring)]
              .map((target) => target.protocol)} />}
        {device.profiles.map((profile) => <ProfileRow key={profile.id} item={profile} interfaces={data.interfaces} name={profile.name}>
          {profile.adopted && <span className="text-xs text-muted">{t("adoption.manual")}</span>}
          {profile.allowed && !profile.retiring && <Priority value={profile.priority} />}
          <ProfileStatus profile={profile} />
          {may && !profile.retiring && profile.allowed &&
            <ProfileSettingsButton personal id={profile.id} protocol={profile.protocol} name={profile.name || profile.interfaceId} />}
          {may && !profile.retiring && profile.allowed &&
            <button type="button" className={tool}
              aria-label={`${t("personal.renameProfile")} · ${profile.name || profile.interfaceId}`}
              onClick={() => setTarget({ ...identity, kind: "profile", deviceId: device.id, profileId: profile.id, name: profile.name ?? "" })}>
              {t("personal.rename")}
            </button>}
        </ProfileRow>)}
      </section>
    ))}
    {may && target && <PersonalNameDialog target={target}
      stale={"stamp" in target && target.stamp !== owner.stamp} close={() => setTarget(null)} />}
    {may && assign !== null && <AdoptionDialog ownerId={owner.id} deviceId={assign} close={() => setAssign(null)} />}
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
          <ProfileRow item={profile} interfaces={data.interfaces} name={profile.name}><ProfileStatus profile={profile} /></ProfileRow>
        </div>)}
      </section>
    })}
  </>
}
