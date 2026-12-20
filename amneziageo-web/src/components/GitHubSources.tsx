import { useState } from "react"
import type { GitHubSource, SyncStatus, useReleaseSync } from "@/api/releaseSync"
import { Dialog } from "@/components/Dialog"
import { Flag, Line } from "@/components/fields"
import { FieldError } from "@/components/FormValidation"
import { defaultRepository, githubChange, maxRepositories, repositoryUrl } from "@/components/releaseSyncState"
import { RequestProblem } from "@/components/RequestProblem"
import { RowActions } from "@/components/RowActions"
import { chip, danger, label, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

type Edit = { kind: "add" | "defaults" | "reset"; source?: never } | { kind: "edit" | "remove"; source: GitHubSource }
type Props = { status: SyncStatus; disabled: boolean; change: ReturnType<typeof useReleaseSync>["change"] }

function Repository({ url }: { url: string }) {
  const repository = repositoryUrl(url)
  return repository && (
    <a className="min-w-0 wrap-anywhere text-sm text-brand-ink hover:underline" href={repository} target="_blank" rel="noreferrer">
      {repository}
    </a>
  )
}

export function GitHubSources({ status, disabled, change }: Props) {
  const t = useText()
  const [edit, setEdit] = useState<Edit | null>(null)
  const full = status.github.length >= maxRepositories
  const hasDefault = status.github.some((source) => source.isDefault || repositoryUrl(source.url) === (status.preset?.source.url ?? defaultRepository))

  function open(next: Edit | null) {
    change.reset()
    setEdit(next)
  }

  return (
    <div className="flex min-w-0 flex-col gap-2 sm:col-span-2">
      <div className="flex flex-wrap items-center gap-2">
        <span className="mr-auto text-sm font-medium text-ink">GitHub Releases</span>
        <button type="button" className={tool} disabled={disabled || full}
          onClick={() => open({ kind: "add" })}>{t("clientUpdates.addSource")}</button>
        <button type="button" className={tool} disabled={disabled || (full && !hasDefault)}
          onClick={() => open({ kind: hasDefault ? "reset" : "defaults" })}>{t(hasDefault ? "clientUpdates.resetDefault" : "clientUpdates.addDefault")}</button>

      </div>
      {status.github.map((source) => (
        <div key={source.url} className="flex flex-wrap items-center gap-2 border-t border-line pt-2">
          <div className="mr-auto min-w-0"><Repository url={source.url} /></div>
          <div className="flex items-center gap-2">
            {source.stable && <span className={chip}>Stable</span>}
            {source.beta && <span className={chip}>Beta</span>}
            {source.automatic != null && <span className={chip}>{t(source.automatic ? "clientUpdates.autoMode" : "clientUpdates.manualMode")}</span>}
            <RowActions title={t("clientUpdates.sourceActions")} disabled={disabled} actions={[
              { label: t("releases.edit"), onPick: () => open({ kind: "edit", source }) },
              { label: t("clientUpdates.removeSource"), alarming: true, onPick: () => open({ kind: "remove", source }) },
            ]} />
          </div>
        </div>
      ))}
      {edit && <SourceDialog status={status} disabled={disabled} change={change} edit={edit} close={() => open(null)} />}
    </div>
  )
}

function SourceDialog({ status, disabled, change, edit, close }: Props & { edit: Edit; close: () => void }) {
  const t = useText()
  const [draft, setDraft] = useState<GitHubSource>(edit.source ?? { url: "", stable: true, beta: false })
  const { kind } = edit
  const editing = kind === "add" || kind === "edit"
  const preset = status.preset ?? { source: { url: defaultRepository, stable: true, beta: false }, automatic: true }
  const title = {
    add: t("clientUpdates.newRepository"),
    edit: t("clientUpdates.editRepository"),
    remove: t("clientUpdates.removeRepository"),
    defaults: t(status.available ? "clientUpdates.useDefault" : "clientUpdates.enableDefault"),
    reset: t("clientUpdates.resetDefaultTitle"),
  }[kind]
  const result = kind === "defaults" || kind === "reset"
    ? { action: "defaults" } as const
    : githubChange(status, edit.source?.url, editing ? draft : undefined)
  const failure = "error" in result ? result.error : null
  const action = "action" in result ? result.action : null
  const blocked = disabled || !action
  const cancel = () => { if (!change.isPending) close() }

  function apply() {
    if (!blocked && action) {
      change.mutate(action, { onSuccess: close })
    }
  }

  return (
    <Dialog title={title} onClose={cancel} actions={
      <div className="grid w-full auto-rows-fr gap-2 min-[480px]:grid-cols-2">
        <button type="button" className={secondary} disabled={change.isPending} onClick={cancel}>{t("action.cancel")}</button>
        <button type="button" className={kind === "remove" ? danger : primary} disabled={blocked}
          onClick={apply} aria-busy={change.isPending}>
          {change.isPending && <span className="mr-2 inline-block size-3 animate-spin rounded-full border-2 border-current border-r-transparent" />}
          {change.isPending ? t("clientUpdates.saving") : kind === "remove" ? t("action.delete")
            : kind === "add" ? t("action.add") : editing ? t("settings.save") : t("action.confirm")}
        </button>
      </div>
    }>
      {editing && (
        <fieldset className="flex min-w-0 flex-col gap-3" disabled={change.isPending}>
          <Line id="release-repository" caption={t("clientUpdates.repository")} placeholder={preset.source.url}
            value={draft.url} onChange={(url) => setDraft({ ...draft, url })}
            fault={draft.url && failure && failure !== "clientUpdates.channelRequired" ? t(failure) : ""} />
          <div className={label}>{t("clientUpdates.channels")}</div>
          <div className="flex flex-wrap gap-5">
            <Flag id="release-stable" caption="Stable" value={draft.stable} onChange={(stable) => setDraft({ ...draft, stable })} />
            <Flag id="release-beta" caption="Beta" value={draft.beta} onChange={(beta) => setDraft({ ...draft, beta })} />
          </div>
        </fieldset>
      )}
      {(kind === "defaults" || kind === "reset") && <div className="space-y-2">
        <Repository url={preset.source.url} />
        <div className="flex flex-wrap gap-2">
          {preset.source.stable && <span className={chip}>Stable</span>}
          {preset.source.beta && <span className={chip}>Beta</span>}
          <span className={chip}>{t(preset.automatic ? "clientUpdates.autoMode" : "clientUpdates.manualMode")}</span>
        </div>
      </div>}
      {kind === "remove" && <Repository url={edit.source.url} />}
      {failure && (!editing || failure === "clientUpdates.channelRequired") && <FieldError>{t(failure)}</FieldError>}
      {change.error && <div role="alert" className="mt-2 text-alarm"><RequestProblem error={change.error} /></div>}
    </Dialog>
  )
}
