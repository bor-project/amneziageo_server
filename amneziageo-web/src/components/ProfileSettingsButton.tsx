import { useId, useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "@/api/client"
import { Dialog } from "@/components/Dialog"
import { FieldError } from "@/components/FormValidation"
import { RequestProblem } from "@/components/RequestProblem"
import { ProfileAccessButton } from "@/components/ProfileAccessButton"
import { changed, optionsFor, sectionIds, setMode, validMtu } from "@/components/profileSettings"
import type { ProfileSettings, Protocol, Section, SectionId } from "@/components/profileSettings"
import { field, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

type Target = { id: string; protocol: Protocol; name: string; personal?: boolean }

const labels: Record<string, TextKey> = {
  auto: "dns.modeAuto", manual: "profileSettings.manual",
  "0": "clientInfo.disabled", "1": "clientInfo.enabled", off: "clientInfo.disabled", on: "clientInfo.enabled",
}

export function ProfileSettingsButton(props: Target) {
  const t = useText()
  const [open, setOpen] = useState(false)
  const kind = props.personal ? "personal" : props.protocol
  const path = "/personal/profile-settings/" + kind + "/" + props.id
  const title = t("profileSettings.title")
  return <>
    <button type="button" className={tool} aria-label={title + " · " + props.name} onClick={() => setOpen(true)}>
      {title}
    </button>
    <ProfileAccessButton kind={kind} id={props.id} name={props.name} />
    {open && <SettingsDialog key={path} {...props} path={path} close={() => setOpen(false)} />}
  </>
}

function SettingsDialog({ path, name, protocol, personal, close }: Target & { path: string; close: () => void }) {
  const t = useText()
  const cache = useQueryClient()
  const [draft, setDraft] = useState<Section[] | null>(null)
  const read = useQuery({
    queryKey: ["profile-settings", path],
    queryFn: async ({ signal }) => (await client.get<ProfileSettings>(path, { signal })).data,
    retry: false, gcTime: 0, staleTime: Infinity,
  })
  const save = useMutation({
    mutationFn: (settings: ProfileSettings) => client.put(path, settings),
    onSuccess: () => {
      if (personal) void cache.invalidateQueries({ queryKey: ["personal"] })
      close()
    },
  })
  const sections = draft ?? read.data?.sections ?? []
  const modified = read.data && changed(sections, read.data.sections)
  const valid = !sections.some((item) => item.id === "mtu" && !validMtu(item.value))
  const cancel = () => { if (!save.isPending) close() }
  function submit() {
    if (read.data && modified && valid && !save.isPending) save.mutate({ revision: read.data.revision, sections })
  }

  return <Dialog wide title={t("profileSettings.title")} onClose={cancel}
    actions={<div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} disabled={save.isPending} onClick={cancel}>{t("configs.cancel")}</button>
      <button type="button" className={primary} disabled={!modified || !valid || save.isPending} onClick={submit}>
        {t("clients.save")}
      </button>
    </div>}>
    <div className="space-y-3">
      <div className="space-y-1">
        <h3 className="font-semibold">{t("profileSettings.server")}</h3>
        <div className="wrap-anywhere">{protocol === "awg" ? "AmneziaWG" : "Xray"} · {name}</div>
      </div>
      {read.isPending && <div role="status">{t("clients.loading")}</div>}
      {read.error && <RequestProblem error={read.error} />}
      {read.data && <div>
        <h3 className="flex flex-wrap justify-between gap-2 border-b border-line pb-2 font-semibold">
          {t("profileSettings.client")}
          <span className="font-normal text-muted">{t("profileSettings.revision", { version: read.data.revision })}</span>
        </h3>
        <SettingsFields protocol={protocol} sections={sections} disabled={save.isPending} edit={setDraft} />
      </div>}
      {save.error && <RequestProblem error={save.error} />}
    </div>
  </Dialog>
}

export function SettingsFields({ protocol, sections, disabled, edit }: {
  protocol: Protocol; sections: Section[]; disabled: boolean; edit: (sections: Section[]) => void
}) {
  return <div className="divide-y divide-line">
    {sectionIds(protocol).map((id) => <SettingRow key={id} id={id} section={sections.find((item) => item.id === id)}
      disabled={disabled} change={(next) => {
        const rest = sections.filter((item) => item.id !== id)
        edit(next ? [...rest, next] : rest)
      }} />)}
  </div>
}

function SettingRow({ id, section, disabled, change }: {
  id: SectionId; section?: Section; disabled: boolean; change: (next?: Section) => void
}) {
  const t = useText()
  const select = useId()
  const caption = t(`profileSettings.${id}`)
  const mode = section ? section.required ? "required" : "recommended" : "local"
  const manual = section && id === "mtu" && section.value !== "auto"
  const range = t("profileSettings.mtuRange")
  return <div className="grid items-center gap-2 py-3 sm:grid-cols-[minmax(0,1fr)_11rem_12rem]">
    <label htmlFor={select} className="font-medium">{caption}</label>
    <select id={select} className={field} disabled={disabled} value={mode}
      onChange={(event) => change(setMode(id, event.target.value, section))}>
      <option value="local">{t("profileSettings.local")}</option>
      <option value="recommended">{t("profileSettings.recommended")}</option>
      <option value="required">{t("profileSettings.required")}</option>
    </select>
    {section && <div className="space-y-2">
      <select aria-label={t("profileSettings.value", { name: caption })} className={field} disabled={disabled}
        value={manual ? "manual" : section.value} onChange={(event) => {
          const value = event.target.value
          change({ ...section, value: value === "manual" ? "" : value })
        }}>
        {optionsFor(id, section.required).map((choice) =>
          <option key={choice} value={choice}>{t(labels[choice])}</option>)}
      </select>
      {manual && <>
        <input aria-label={range} type="number" min={1280} max={1500} inputMode="numeric"
          className={field} disabled={disabled} value={section.value} placeholder="1280–1500"
          onChange={(event) => change({ ...section, value: event.target.value })} />
        {!validMtu(section.value) && <FieldError>{range}</FieldError>}
      </>}
    </div>}
  </div>
}
