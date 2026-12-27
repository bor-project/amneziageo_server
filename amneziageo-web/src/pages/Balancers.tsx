import { RequestProblem } from "@/components/RequestProblem"
import { useState } from "react"
import { Link, useNavigate, useSearchParams } from "react-router-dom"
import { useBalanceSettings, useBalancers, useMoveBalancer, useSaveBalanceSettings } from "@/api/balancers"
import { useFailure } from "@/api/failure"
import { scopes } from "@/api/scopes"
import { Find, Line } from "@/components/fields"
import { parseMemberLimit } from "@/components/balancerLimit"
import { Move } from "@/components/Move"
import { RoutingSettings, RoutingToolbar } from "@/components/RoutingEditor"
import { Rows } from "@/components/Rows"
import { alarmLine, card, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { GroupState, Members } from "@/components/RouteStates"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

export function Balancers() {
  const t = useText()
  const user = useAppSelector((state) => state.auth.user)
  const navigate = useNavigate()
  const [params, setParams] = useSearchParams()
  const groups = useBalancers()
  const move = useMoveBalancer()
  const failed = useFailure(groups)
  const may = holds(user, scopes.manageRouting)
  const find = params.get("find") ?? ""
  const all = groups.data ?? []
  const shown = all.filter((group) => (group.name + " " + group.members.join(" ")).toLowerCase().includes(find.trim().toLowerCase()))
  function filter(value: string) {
    const next = new URLSearchParams(params)
    next.delete("edit")
    if (value === "") {
      next.delete("find")
    } else {
      next.set("find", value)
    }
    setParams(next, { replace: true })
  }

  return (
    <>
      <RoutingToolbar onAdd={may && groups.isSuccess ? () => navigate("/routing/balancers/new") : undefined}>
        <Find value={find} onChange={filter} className="min-w-0 flex-[1_1_12rem] sm:max-w-72" />
        {may && <MemberLimit largest={all.reduce((count, group) => Math.max(count, group.members.length), 0)} />}
      </RoutingToolbar>
      <div className={card}>
        {failed !== null && <div className={alarmLine}><RequestProblem error={failed} /></div>}
        {groups.isPending && <div className="p-4 text-muted">{t("outbounds.loading")}</div>}
        {groups.data !== undefined && <Rows name="routing-balancers" items={shown} keyOf={(group) => group.id}
          drag={may && find === "" ? {
            title: t("rules.drag"),
            disabled: move.isPending,
            onMove: (one, to, up) => void move.mutateAsync({ id: one.id, up, targetId: to.id }).catch(() => undefined),
          } : undefined}
          columns={[
            { key: "name", caption: t("routing.balancer"), width: 220, lead: true,
              cell: (group) => <div>
                {may ? <Link to={`/routing/balancers/${group.id}/edit`} className="font-semibold text-ink [overflow-wrap:anywhere] hover:text-brand-ink">{group.name}</Link> : group.name}
                <div className="mt-1 text-xs"><GroupState balancer={group} t={t} /></div>
              </div> },
            { key: "members", caption: t("routing.linkedServers"), cell: (group) => <Members members={group.state.members} /> },
            { key: "strategy", caption: t("balancers.strategy"), width: 160,
              cell: (group) => t(group.strategy === "random" ? "balancers.random" : group.strategy === "best" ? "balancers.best" : "balancers.priority") },
            { key: "actions", caption: t("balancers.actions"), width: 128, tail: true,
              cell: (group) => may && <div className="flex justify-end gap-1">
                <Move first={all[0]?.id === group.id || move.isPending}
                  last={all.at(-1)?.id === group.id || move.isPending}
                  upTitle={t("outbounds.up")} downTitle={t("outbounds.down")}
                  onMove={(up) => void move.mutateAsync({ id: group.id, up }).catch(() => undefined)} />
                <RoutingSettings onClick={() => navigate(`/routing/balancers/${group.id}/edit`)} />
              </div> },
          ]}
        />}
      </div>
      {move.error && <div className="mt-2 text-sm text-alarm"><RequestProblem error={move.error} /></div>}
    </>
  )
}

function MemberLimit({ largest }: { largest: number }) {
  const t = useText()
  const settings = useBalanceSettings()
  const save = useSaveBalanceSettings()
  const [draft, setDraft] = useState<string>()
  const current = settings.data?.maxMembers
  const text = draft ?? current?.toString() ?? ""
  const value = parseMemberLimit(text)
  const fault = draft === undefined ? "" : value === null ? t("error.badBalanceLimit")
    : value < largest ? t("error.balanceLimitInUse") : ""
  const disabled = current === undefined || value === current || fault !== "" || save.isPending

  return <form className="min-w-0 flex-[1_1_15rem] sm:max-w-72" onSubmit={(event) => {
    event.preventDefault()
    if (disabled || value === null) { return }
    save.mutate(value, { onSuccess: () => setDraft(undefined) })
  }}>
    <Line id="balancer-limit" caption={t("balancers.maxMembers")} disabled={current === undefined || save.isPending}
      value={text} onChange={(next) => { save.reset(); setDraft(next) }} fault={fault}
      after={<button type="submit" className={secondary} disabled={disabled}>
        {t(save.isPending ? "balancers.busy" : "balancers.save")}
      </button>} />
    {(save.error || settings.error) && <div role="alert" className="mt-1 text-xs text-alarm">
      <RequestProblem error={save.error ?? settings.error} />
    </div>}
  </form>
}
