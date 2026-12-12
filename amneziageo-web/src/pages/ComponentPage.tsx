import { Link, Navigate, useNavigate } from "react-router-dom"
import { complaint } from "@/api/auth"
import { useChangeComponent, useComponents } from "@/api/components"
import type { ComponentRole, ComponentState, InstalledComponent } from "@/api/components"
import { scopes } from "@/api/scopes"
import { ComponentStatus } from "@/components/ComponentStatus"
import { EditorClose } from "@/components/EditorExit"
import { Glyph } from "@/components/Glyph"
import { card, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

export function ComponentPage({ role }: { role: ComponentRole }) {
  const t = useText()
  const catalog = useComponents()
  const component = catalog.data?.[role]

  if (component === undefined) {
    return catalog.error === null
      ? <div className="mt-4 text-sm text-muted">{t("page.loading")}</div>
      : <div className="mt-4 text-sm text-alarm" role="alert">{t(complaint(catalog.error))}</div>
  }

  if (!component.installed) {
    return <Navigate to="/settings/servers" replace />
  }

  return <ComponentControls key={role} role={role} component={component} queryError={catalog.error} />
}

function ComponentControls({
  role,
  component,
  queryError,
}: {
  role: ComponentRole
  component: InstalledComponent
  queryError: Error | null
}) {
  const t = useText()
  const navigate = useNavigate()
  const user = useAppSelector((s) => s.auth.user)
  const change = useChangeComponent(role)
  const may = holds(user, scopes.manageAccess) && (role !== "updates" || holds(user, scopes.manageClientUpdates))
  const state: ComponentState = queryError === null ? component.state : "unknown"
  const action = state === "running" ? "stop" : "start"
  const currentAction = change.isPending ? change.variables : action
  const fault = change.error ?? queryError
  const local = component.kind === "local"
  const settings = role === "updates" ? "/settings/client-updates" : "/settings/subscriptions"

  return (
    <div className="mt-4 flex flex-col gap-4">
      <EditorClose onClose={() => navigate("/settings/servers")} pending={change.isPending} />
      <section className={`flex flex-wrap items-center justify-between gap-4 p-4 ${card}`}>
        <dl className="grid grid-cols-[auto_1fr] items-baseline gap-x-4 gap-y-2 text-sm">
          <dt className="text-muted">{t("components.state")}</dt>
          <dd className="font-medium" aria-live="polite"><ComponentStatus state={state} /></dd>
          {component.kind !== "none" && (
            <>
              <dt className="text-muted">{t("components.kind")}</dt>
              <dd>{t(local ? "components.local" : component.kind === "docker" ? "components.docker" : "components.package")}</dd>
            </>
          )}
        </dl>
        {may && local && (
          <Link className={secondary} to={settings}>
            {t(role === "updates" ? "tab.clientUpdates" : "tab.subscriptions")}
          </Link>
        )}
        {may && !local && (state === "stopped" || state === "running" || change.isPending) && (
          <button
            type="button"
            className={`inline-flex items-center gap-2 ${currentAction === "start" ? primary : secondary}`}
            disabled={change.isPending}
            aria-busy={change.isPending}
            onClick={() => change.mutate(action)}
          >
            {change.isPending && <Glyph name="refresh" className="size-4 motion-safe:animate-spin" />}
            {change.isPending
              ? t(currentAction === "start" ? "components.starting" : "components.stopping")
              : t(action === "start" ? "components.start" : "components.stop")}
          </button>
        )}
      </section>
      {fault !== null && <div className="text-sm text-alarm" role="alert">{t(complaint(fault))}</div>}
    </div>
  )
}
