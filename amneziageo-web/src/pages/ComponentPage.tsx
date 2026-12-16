import { RequestProblem } from "@/components/RequestProblem"
import type { ReactNode } from "react"
import { useChangeComponent, useComponents, useEmbedded } from "@/api/components"
import type { ComponentRole, ComponentState, InstalledComponent } from "@/api/components"
import { useProxies } from "@/api/proxies"
import { scopes } from "@/api/scopes"
import { ComponentStatus } from "@/components/ComponentStatus"
import { LinkedServers } from "./Servers"
import { Glyph } from "@/components/Glyph"
import { card, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

export function ComponentPage({ role, children }: { role: ComponentRole; children: ReactNode }) {
  const user = useAppSelector((s) => s.auth.user)
  const read = holds(user, scopes.readState)
  const catalog = useComponents(read)
  const component = catalog.data?.[role]
  const embedded = useEmbedded()
  const canEdit = role === "proxy" ? read : holds(user, scopes.manageAccess)
    && (role !== "updates" || holds(user, scopes.manageClientUpdates))

  return <>
    {read && component && <div className="mt-4 flex min-w-0 flex-col gap-4">
      <ComponentControls key={role} role={role} component={component} queryError={catalog.error} />
      <LinkedServers role={role} />
    </div>}
    {embedded(role) && canEdit && children}
  </>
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
  const user = useAppSelector((s) => s.auth.user)
  const change = useChangeComponent(role)
  const may = holds(user, scopes.manageAccess) && (role !== "updates" || holds(user, scopes.manageClientUpdates))
    && (role !== "proxy" || holds(user, scopes.manageProxies))
  const state: ComponentState = queryError === null ? component.state : "unknown"
  const action = state === "running" ? "stop" : "start"
  const currentAction = change.isPending ? change.variables : action
  const fault = change.error ?? queryError
  const local = component.kind === "local"
  const localProxy = local && role === "proxy"
  const proxies = useProxies(localProxy)
  const needsProxy = localProxy && action === "start" && !proxies.data?.some(proxy => proxy.hosted && proxy.isEnabled)

  return (
    <>
      <section className={`flex flex-wrap items-center justify-between gap-4 p-4 ${card}`}>
        <div className="min-w-0 flex-1 basis-44">
          <h2 className="text-sm font-semibold text-ink">{t("servers.local")}</h2>
          <p className="mt-1 break-all text-sm text-muted">{window.location.host}</p>
        </div>
        <dl className="grid min-w-0 grid-cols-[auto_1fr] items-baseline gap-x-4 gap-y-1 text-sm">
          <dt className="text-muted">{t("components.state")}</dt>
          <dd className="font-medium" aria-live="polite"><ComponentStatus role={role} component={component} state={state} /></dd>
          {component.kind !== "none" && (
            <>
              <dt className="text-muted">{t("components.kind")}</dt>
              <dd>{t(local ? "components.local" : component.kind === "docker" ? "components.docker" : "components.package")}</dd>
            </>
          )}
        </dl>
        {may && (!local || localProxy) && (state === "stopped" || state === "running" || change.isPending) && (
          <button
            type="button"
            className={`inline-flex w-48 max-w-full shrink-0 items-center justify-center gap-2 ${currentAction === "start" ? primary : secondary}`}
            disabled={change.isPending || needsProxy}
            title={needsProxy && proxies.isSuccess ? t("components.enableProxy") : undefined}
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
      {fault !== null && <div className="text-sm text-alarm" role="alert"><RequestProblem error={fault} /></div>}
    </>
  )
}
