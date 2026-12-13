import { RequestProblem } from "@/components/RequestProblem"
import { useState } from "react"
import { Link, Navigate, useNavigate, useParams } from "react-router-dom"
import { useBalancers, useRemoveBalancer } from "@/api/balancers"
import { useOutbounds } from "@/api/outbounds"
import { useRoutingEntries } from "@/api/routingEntries"
import type { RouteLink } from "@/api/routingEntries"
import { useTail } from "@/components/crumbs"
import { RouteReplacement } from "@/components/Holders"
import type { RouteDestination } from "@/components/Holders"
import { card, danger, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { useSpot } from "@/store/spots"

export function BalancerRemove() {
  const t = useText()
  const navigate = useNavigate()
  const back = useSpot("/routing/balancers")
  const { balancerId } = useParams()
  const balancers = useBalancers()
  const entries = useRoutingEntries()
  const outbounds = useOutbounds()
  const remove = useRemoveBalancer()
  const [replacements, setReplacements] = useState<Record<number, RouteDestination>>({})
  const all = balancers.data ?? []
  const held = all.find((one) => one.id === Number(balancerId))

  useTail(
    held === undefined
      ? []
      : [{ label: held.name, to: `/routing/balancers/${held.id}/edit` }, { label: t("balancers.remove") }],
  )

  if (held === undefined) {
    return balancers.data === undefined ? (
      <div className="mt-4 text-sm text-muted">{t("outbounds.loading")}</div>
    ) : (
      <Navigate to={back} replace />
    )
  }

  const references = (entries.data ?? []).filter((entry) => entry.action === "out" && entry.outbound === held.name)
  const ruleLinks: RouteLink[] = references.map((entry) => ({
    id: entry.id,
    fromAction: entry.action,
    fromOutbound: entry.outbound,
    action: replacements[entry.id]?.action ?? "",
    outbound: replacements[entry.id]?.outbound ?? "",
  }))

  return (
    <div className="mt-4 flex max-w-[35rem] flex-col gap-4">
      <h2 className="text-[22px] font-semibold">{t("balancers.removeTitle", { name: held.name })}</h2>

      <div className={`border-alarm-line p-4 ${card}`}>
        <div className="text-[13px] font-semibold text-alarm">{t("action.forever")}</div>
        <div className="mt-1 text-[13px] text-muted">{held.members.join(", ")}</div>
      </div>

      {references.length > 0 && <div className={`flex flex-col gap-3 p-4 ${card}`}>
        {references.map((entry) => <RouteReplacement key={entry.id} id={`remove-balancer-rule-${entry.id}`}
          ruleName={entry.isDefault ? t("routing.defaultRow") : entry.name} previous={held.name}
          outbounds={outbounds.data ?? []} groups={all} value={replacements[entry.id]} disabled={remove.isPending}
          onChange={(destination) => setReplacements((saved) => ({ ...saved, [entry.id]: destination }))} />)}
      </div>}
      {entries.isPending && <div className="text-sm text-muted">{t("rules.loading")}</div>}
      {entries.isError && <div className="text-sm text-alarm"><RequestProblem error={entries.error} /></div>}

      {remove.error !== null && <div className="text-sm text-alarm"><RequestProblem error={remove.error} /></div>}

      <div className="flex justify-end gap-2">
        <Link to={back} className={`flex h-10 items-center ${secondary}`}>
          {t("action.backToList")}
        </Link>
        <button
          type="button"
          onClick={() => remove.mutate({ id: held.id, ruleLinks }, {
            onSuccess: () => navigate(back),
            onError: () => { void entries.refetch() },
          })}
          disabled={remove.isPending || !entries.isSuccess || ruleLinks.some((link) => !link.action)}
          className={danger}
        >
          {t("balancers.remove")}
        </button>
      </div>
    </div>
  )
}
