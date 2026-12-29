import { useState } from "react"
import { Link } from "react-router-dom"
import { v4 } from "uuid"
import type { AccessTemplate, Directory, Draft, Owner, OwnerDraft } from "@/api/personal"
import { useEditorExit } from "@/components/EditorExit"
import { Knob } from "@/components/fields"
import {
  adoptedProfiles, combined, nameTaken, ownerDraft, sameOptions, selected, selecting, targetKey,
  updateOwnerRank, updateRank, withAdoptedPriorities,
} from "@/components/personal"
import { TemplateName } from "@/components/PersonalParts"
import { PersonalReview } from "@/components/PersonalReview"
import { PersonalTargets } from "@/components/PersonalTargets"
import { card, field, footer, footerAlert, label, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"
import { same } from "@/store/draftSlice"

type EditorProps = {
  data: Directory
  close: () => void
  reload: () => Promise<void>
}

export function TargetEditor({ data, template, close, reload, may }: EditorProps & {
  template: AccessTemplate; may: boolean
}) {
  const t = useText()
  const [original] = useState(template)
  const [selection, setSelection] = useState(original.selection)
  const [review, setReview] = useState<Draft | null>(null)
  const dirty = !sameOptions(original.selection, selection)
  const { leave, prompt } = useEditorExit(dirty && !review, false)
  const count = data.owners.filter((row) => row.templateId === original.id).length

  return <>
    <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
      <Link to="/clients/templates" className="min-w-0 wrap-anywhere text-brand-ink hover:underline">
        ‹ {t("tab.templates")} / <TemplateName template={original} />
      </Link>
      <Link to={`/clients?plan=${original.id ?? "default"}`} className="text-brand-ink hover:underline">
        {t("personal.members")} · {count} ›
      </Link>
    </div>
    <PersonalTargets interfaces={data.interfaces} original={original.selection} selection={selection} readOnly={!may}
      onChange={(item, rank) => setSelection(updateRank(selection, selection, item, rank, selecting))} />
    {may && <EditorBar disabled={!dirty} cancel={() => leave(close)} next={() => setReview({
      kind: "template", templateId: original.id, stamp: original.stamp, selection,
    })} />}
    {may && review && <PersonalReview draft={review} close={() => setReview(null)} reload={reload} saved={() => leave(close)} />}
    {!review && prompt}
  </>
}

function newOwner(): OwnerDraft {
  return {
    kind: "owner", ownerId: v4(), stamp: "", name: "", templateId: null, deviceLimit: 0,
    enabled: true, published: true, routesOnDemand: false, included: [], excluded: [],
  }
}

export function PersonalEditor({ data, owner, close, saved, reload }: EditorProps & {
  owner?: Owner; saved: (id: string) => void
}) {
  const t = useText()
  const [original] = useState(() => owner ? ownerDraft(owner) : newOwner())
  const [draft, setDraft] = useState(original)
  const [review, setReview] = useState<Draft | null>(null)
  const [limit, setLimit] = useState(String(original.deviceLimit || ""))
  const template = data.templates.find((entry) => entry.id === draft.templateId)
  const selection = template ? combined(template, draft) : []
  const assigned = owner ? adoptedProfiles(owner) : []
  const profiles = assigned.map(({ profile }) => profile)
  const choices = withAdoptedPriorities(draft, profiles, selection)
  const name = draft.name.trim()
  const value = Number(limit)
  const change = { ...choices, name, deviceLimit: value }
  const dirty = !same(change, original)
  const { leave, prompt } = useEditorExit(dirty && !review, false)
  const duplicate = nameTaken(data.owners, original, name)
  const modified = draft.included.length + draft.excluded.length > 0 ||
    choices.adoptedPriorities?.some((item) => item.priority !== null)
  const allowed = owner?.devices.filter((one) => one.allowed && !one.revoked).length ?? 0
  const invalid = !Number.isInteger(value) || value < 0 || value > 2147483647
  const unavailable = selection.some((one) => !selected(owner?.effective ?? [], one) &&
    !data.interfaces.some((entry) => entry.available && targetKey(entry) === targetKey(one)))
  const priorities = [...selection, ...(choices.adoptedPriorities ?? [])].flatMap((item) => item.priority ?? [])
  const fault = !template ? t("personal.missing")
    : duplicate ? t("personal.duplicate")
    : invalid ? t("personal.badLimit")
    : value > 0 && value < allowed ? t("personal.atLimit")
    : unavailable ? t("personal.removeUnavailable")
    : new Set(priorities).size !== priorities.length ? t("personal.priorityConflict")
    : ""

  return <>
    <section className={`grid gap-4 p-4 sm:grid-cols-2 ${card}`}>
      <label className={label}>
        {t("clients.name")}
        <input className={`mt-1 ${field}`} required maxLength={128} value={draft.name}
          onChange={(event) => setDraft({ ...draft, name: event.target.value })} />
      </label>
      <label className={label}>
        {t("clients.template")}
        <select className={`mt-1 ${field}`} value={draft.templateId ?? ""}
          onChange={(event) => setDraft({ ...draft, templateId: Number(event.target.value) || null })}>
          {!template && <option value={draft.templateId ?? ""} disabled>{t("clients.noConfig")}</option>}
          {data.templates.map((entry) => <option key={entry.id ?? "default"} value={entry.id ?? ""}>
            {entry.id === null ? t("clients.noTemplate") : entry.name}
          </option>)}
        </select>
      </label>
      <label className={label}>
        {t("personal.limit")}
        <input type="text" inputMode="numeric" className={`mt-1 ${field}`} placeholder={t("personal.unlimited")} maxLength={10}
          value={limit} onChange={(event) => { if (/^\d*$/.test(event.target.value)) setLimit(event.target.value) }} />
      </label>
      <div className="space-y-3">
        <label className="flex items-center justify-between gap-3 text-sm">
          {t("personal.access")}
          <Knob value={draft.enabled} title={t("personal.access")} onChange={(enabled) => setDraft({ ...draft, enabled })} />
        </label>
        <label className="flex items-center justify-between gap-3 text-sm">
          {t("personal.routesOnDemand")}
          <Knob value={draft.routesOnDemand} title={t("personal.routesOnDemand")}
            onChange={(routesOnDemand) => setDraft({ ...draft, routesOnDemand })} />
        </label>
        <label className="flex items-center justify-between gap-3 text-sm">
          {t("personal.published")}
          <Knob value={draft.published} title={t("personal.published")} onChange={(published) => setDraft({ ...draft, published })} />
        </label>
      </div>
    </section>
    {template && <>
      <div className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <span className="min-w-0 wrap-anywhere">{t(modified ? "personal.custom" : "personal.inherited")} · <TemplateName template={template} /></span>
        <button type="button" className={tool} disabled={!modified}
          onClick={() => setDraft({ ...draft, included: [], excluded: [], adoptedPriorities: undefined })}>{t("personal.inherit")}</button>
      </div>
      <PersonalTargets interfaces={data.interfaces} original={owner?.effective ?? []} inherited={template.selection}
        selection={selection} assigned={assigned} manual={choices.adoptedPriorities}
        onChange={(item, rank, manual) => setDraft(updateOwnerRank(choices, template, item, rank, manual))} />
    </>}
    <EditorBar fault={fault} disabled={!dirty || !name || !!fault} cancel={() => leave(close)} next={() => setReview(change)} />
    {review && <PersonalReview draft={review} close={() => setReview(null)}
      saved={() => leave(() => saved(draft.ownerId))} reload={reload} />}
    {!review && prompt}
  </>
}

function EditorBar({ disabled, cancel, next, fault }: {
  disabled: boolean; cancel: () => void; next: () => void; fault?: string
}) {
  const t = useText()
  return <div className={footer}>
    {fault && <div role="alert" className={footerAlert}>{fault}</div>}
    <div className="grid w-full auto-rows-fr gap-2 min-[410px]:max-w-72 min-[410px]:grid-cols-2">
      <button type="button" className={secondary} onClick={cancel}>{t("action.cancel")}</button>
      <button type="button" className={primary} disabled={disabled} onClick={next}>{t("clients.save")}</button>
    </div>
  </div>
}
