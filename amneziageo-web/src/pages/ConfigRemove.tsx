import { RequestProblem } from "@/components/RequestProblem"
import { Link, Navigate, useNavigate, useParams } from "react-router-dom"
import { useClients } from "@/api/clients"
import { useConfigs, useRemoveConfig } from "@/api/configs"
import { useTail } from "@/components/crumbs"
import { RuleLeave } from "@/components/Holders"
import { LinkLine } from "@/components/fields"
import { clientItems } from "@/components/members"
import { card, danger, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { useSpot } from "@/store/spots"

export function ConfigRemove() {
  const t = useText()
  const navigate = useNavigate()
  const back = useSpot("/interfaces")
  const { configId } = useParams()
  const configs = useConfigs()
  const clients = useClients()
  const remove = useRemoveConfig()
  const all = configs.data ?? []
  const held = all.find((one) => one.id === Number(configId))

  useTail(
    held === undefined
      ? []
      : [{ label: held.name, to: `/interfaces/${held.id}/edit` }, { label: t("configs.remove") }],
  )

  if (held === undefined) {
    return configs.data === undefined ? (
      <div className="mt-4 text-sm text-muted">{t("configs.loading")}</div>
    ) : (
      <Navigate to={back} replace />
    )
  }

  const mine = (clients.data ?? []).filter((one) => one.configId === held.id)

  return (
    <div className="mt-4 flex max-w-[35rem] flex-col gap-4">
      <h2 className="text-[22px] font-semibold">{t("configs.removeTitle", { name: held.name })}</h2>

      <div className={`border-alarm-line p-4 ${card}`}>
        <div className="text-[13px] font-semibold text-alarm">{t("action.forever")}</div>
        <div className="mt-1 text-[13px] text-muted">{held.address.join(", ")}</div>
        <div className="text-[13px] text-muted">
          {`${t("configs.clients")}: `}
          {mine.length === 0 ? t("clients.dash") : <LinkLine items={clientItems(mine)} />}
        </div>
        <RuleLeave clients={mine.map((one) => one.name)} inbounds={[held.name]} />
      </div>

      {remove.error !== null && <div className="text-sm text-alarm"><RequestProblem error={remove.error} /></div>}

      <div className="flex justify-end gap-2">
        <Link to={back} className={`flex h-10 items-center ${secondary}`}>
          {t("action.backToList")}
        </Link>
        <button
          type="button"
          onClick={() => void remove.mutateAsync(held.id).then(() => navigate(back))}
          disabled={remove.isPending}
          className={danger}
        >
          {t("configs.remove")}
        </button>
      </div>
    </div>
  )
}
