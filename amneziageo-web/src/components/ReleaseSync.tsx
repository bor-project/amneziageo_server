import { RequestProblem } from "@/components/RequestProblem"
import { useReleaseSync } from "@/api/releaseSync"
import { AdminDetails } from "@/components/AdminDetails"
import { CheckSpinner } from "@/components/CheckSpinner"
import { Part, Switch } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { releaseSyncState, syncAdvice } from "@/components/releaseSyncState"
import { chip, label, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

export function ReleaseSync({ disabled }: { disabled: boolean }) {
  const t = useText()
  const { status, change } = useReleaseSync()
  const state = status.data && releaseSyncState(
    status.data, change.isPending ? change.variables : undefined, disabled || status.isError,
  )
  const error = status.error ?? change.error
  const last = state?.last

  return (
    <Part title={t("clientUpdates.syncTitle")}>
      {status.isPending && <div className="text-sm text-muted">{t("page.loading")}</div>}
      {state && status.data && (
        <>
          <div className="flex flex-wrap items-center justify-between gap-3 sm:col-span-2">
            <div className="flex items-center gap-2">
              <Switch
                id="client-updates-auto-sync"
                caption={t("clientUpdates.syncAutomatic")}
                value={status.data.automatic}
                disabled={!state.mayChange}
                onChange={(automatic) => change.mutate({ automatic })}
              />
              {state.saving && <CheckSpinner />}
            </div>
            <button type="button" className={`inline-flex items-center gap-2 ${secondary}`} id="client-updates-sync"
              disabled={!state.mayRun} aria-busy={state.running} onClick={() => change.mutate("run")}>
              <Glyph name="refresh" className={`size-4 ${state.running ? "motion-safe:animate-spin" : ""}`} />
              {t(state.running ? "clientUpdates.syncRunning" : "clientUpdates.syncNow")}
            </button>
          </div>
          <div className="flex min-w-0 flex-wrap items-center gap-2 sm:col-span-2">
            {state.sources.length > 0 ? (
              <>
                <span className={label}>{t("clientUpdates.syncSources")}</span>
                {state.sources.map((name) => <span className={`break-all ${chip}`} key={name}>{name}</span>)}
              </>
            ) : <span className={label}>{t("clientUpdates.syncNone")}</span>}
          </div>
        </>
      )}
      {state && last && (
        <div role="status" className="flex min-w-0 flex-col gap-1 border-t border-line pt-3 text-sm sm:col-span-2">
          <span className="text-ink-soft">{t("clientUpdates.syncResult", {
            downloaded: last.downloaded, skipped: last.skipped,
          })}</span>
          {last.conflicts > 0 && (
            <div className="text-alarm">
              {t("clientUpdates.syncConflict", { count: last.conflicts })}
              <AdminDetails text={syncAdvice(t("clientUpdates.syncConflictAdmin"), last.conflictIds, state.sources)} />
            </div>
          )}
          {last.failed > 0 && (
            <div className="text-alarm">
              {t("clientUpdates.syncFailed", { count: last.failed })}
              <AdminDetails text={syncAdvice(t("clientUpdates.syncFailedAdmin"), last.failedIds, state.sources)} />
            </div>
          )}
        </div>
      )}
      {error && (
        <div role="alert" className="flex flex-wrap items-center gap-3 text-sm text-alarm sm:col-span-2">
          <RequestProblem error={error} />
          {status.isError && <button type="button" className={tool} disabled={status.isFetching}
            onClick={() => void status.refetch()}>{t("diagnostics.refresh")}</button>}
        </div>
      )}
    </Part>
  )
}
