import { Link } from "react-router-dom"
import { scopes } from "@/api/scopes"
import { primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

type Target = { protocol: "awg"; configId?: number } | { protocol: "xray"; open: () => void }

interface Props {
  target: Target
  hasClients: boolean
  hasInterface: boolean
  canCreateInterface: boolean
  refreshing: boolean
  refresh: () => void
  failed: boolean
}

export function ClientActions({ target, hasClients, hasInterface, canCreateInterface, refreshing, refresh, failed }: Props) {
  const t = useText()
  const user = useAppSelector((state) => state.auth.user)
  const createInterface = !hasInterface && canCreateInterface && holds(user, scopes.manageInterfaces)
  const allowed = !failed && holds(user, scopes.manageClients) && (hasInterface || createInterface)
  const xray = target.protocol === "xray"
  const plus = <span aria-hidden="true">+ </span>

  function action() {
    if (createInterface) {
      return <Link className={primary} to={xray ? "/interfaces/xray/new" : "/interfaces/new"}
        state={{ createClient: target.protocol }}>
        {plus}{t(xray ? "clients.createXrayInterface" : "clients.createAwgInterface")}
      </Link>
    }
    if (target.protocol === "xray") {
      return <button type="button" className={primary} onClick={target.open}>{plus}{t("xrayClient.create")}</button>
    }
    const to = target.configId ? "/clients/new?config=" + target.configId : "/clients/new"
    return <Link className={primary} to={to}>{plus}{t("clients.createAwg")}</Link>
  }

  return <div className="flex flex-wrap items-center gap-2">
    {allowed && action()}
    {!allowed && !hasClients && !failed && <span className="text-sm text-muted">{t("clients.empty")}</span>}
    {(hasClients || failed) && <button type="button" className={secondary} disabled={refreshing} onClick={refresh}>
      {t("xrayClient.refresh")}
    </button>}
  </div>
}
