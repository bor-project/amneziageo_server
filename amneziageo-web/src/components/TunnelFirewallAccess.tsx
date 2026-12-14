import { ValidationMessage } from "@/components/FormValidation"
import { RequestProblem } from "@/components/RequestProblem"
import { useEffect, useRef } from "react"
import { useLocation } from "react-router-dom"
import { FirewallWarnings } from "@/components/FirewallWarning"
import { useOpenPort, useTunnelFirewall } from "@/api/firewall"
import type { PortOwner } from "@/api/firewall"
import { secondary } from "@/components/styles"
import { useText } from "@/i18n"

export function TunnelFirewallAccess({
  id, owner, available, managed, staged, onStage,
}: {
  id?: number
  owner: PortOwner | null
  available: boolean
  managed: boolean
  staged: boolean
  onStage: (enabled: boolean) => void
}) {
  const t = useText()
  const status = useTunnelFirewall(id)
  const open = useOpenPort()
  const blocked = status.data?.checks.filter((check) => check.state === "closed" || check.state === "no-user-allow") ?? []
  const area = useRef<HTMLDivElement>(null)
  const { hash } = useLocation()
  const visible = available || blocked.length > 0 || status.isError
  useEffect(() => {
    if (hash === "#vpn-firewall" && visible) {
      area.current?.focus()
      area.current?.scrollIntoView({ block: "center" })
    }
  }, [hash, visible])
  if (!visible) {
    return null
  }

  return (
    <div ref={area} id="vpn-firewall" tabIndex={-1} className="space-y-2 sm:col-span-2">
      <div className="text-sm font-medium">{t("ports.vpnAccess")}</div>
      {(staged || managed) && (
        <div className="text-sm text-muted">{t(staged ? "ports.vpnOnSave" : "ports.vpnManaged")}</div>
      )}
      {available && !managed && (
        <button type="button" className={secondary} disabled={open.isPending}
          title={t("ports.vpnManageHint")}
          onClick={() => staged || owner === null ? onStage(!staged) : open.mutate(owner)}>
          {t(staged ? "ports.dontOpen" : open.isPending ? "ports.opening" : owner === null ? "ports.vpnOpenOnSave" : "ports.vpnOpen")}
        </button>
      )}
      {open.isError && <div role="alert" className="text-sm text-alarm"><RequestProblem error={open.error} /></div>}
      {status.isError && (
        <div role="alert" className="text-sm text-alarm">
          <ValidationMessage>{t("ports.tunnelCheckFailed")}</ValidationMessage> <button type="button" className="text-brand-ink hover:underline"
            disabled={status.isFetching} onClick={() => void status.refetch()}>{t("ports.retry")}</button>
        </div>
      )}
      <FirewallWarnings checks={blocked} checking={status.isFetching} allow={available && !managed ? owner ? "now" : "save" : undefined}
        staged={staged} commands />
    </div>
  )
}
