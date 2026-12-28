import { RequestProblem } from "@/components/RequestProblem"
import { useState } from "react"
import type { FormEvent } from "react"
import { Link } from "react-router-dom"
import { reason } from "@/api/auth"
import { useClients } from "@/api/clients"
import { useRouteTest, useRoutingEntries } from "@/api/routingEntries"
import type { RouteAnswer, RouteMember, RouteStep } from "@/api/routingEntries"
import { useXrayRoutingChoices, useXrayRoutingTest } from "@/api/xrayRouting"
import type { XrayTestAnswer } from "@/api/xrayRouting"
import { scopes } from "@/api/scopes"
import { balanceLabel } from "@/components/balanceStrategy"
import { Line, Pick } from "@/components/fields"
import { card, primary } from "@/components/styles"
import { useText } from "@/i18n"
import type { Text, TextKey } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"

interface Question {
  target: string
  port: string
  protocol: "tcp" | "udp"
  client: string
  sourcePort: string
}

const start: Question = { target: "", port: "443", protocol: "tcp", client: "", sourcePort: "" }

export function RouteTest() {
  const t = useText()
  const clients = useClients()
  const rules = useRoutingEntries()
  const test = useRouteTest()
  const user = useAppSelector((s) => s.auth.user)
  const may = holds(user, scopes.manageRouting)
  const xray = useXrayRoutingChoices(may).data
  const live = useXrayRoutingTest()
  const [question, setQuestion] = useState(start)
  const [inbound, setInbound] = useState("")
  const [xrayClient, setXrayClient] = useState("")
  const places = new Map((rules.data ?? []).map((one, at) => [one.id, at + 1]))

  const badPort = invalidPort(question.port)
  const badSourcePort = invalidPort(question.sourcePort)

  function put(change: Partial<Question>) {
    test.reset()
    live.reset()
    setQuestion({ ...question, ...change })
  }

  function ask(event: FormEvent) {
    event.preventDefault()
    if (badPort || badSourcePort) { return }
    if (inbound !== "") {
      live.mutate({
        target: question.target.trim(), port: number(question.port), protocol: question.protocol,
        inbound, client: xrayClient || null, sourcePort: number(question.sourcePort),
      })
      return
    }
    test.mutate({
      target: question.target.trim(),
      port: number(question.port),
      protocol: question.protocol,
      client: question.client,
      sourcePort: number(question.sourcePort),
    })
  }

  return (
    <div className="mt-4 flex flex-col gap-4">
      <form onSubmit={ask} className={`grid grid-cols-1 gap-3.5 p-4.5 sm:grid-cols-2 lg:grid-cols-6 ${card}`}>
        <Line
          id="test-target"
          fault={question !== start && !question.target.trim() ? t("error.badTestTarget") : ""}
          caption={t("test.target")}
          value={question.target}
          onChange={(target) => put({ target })}
          wide
        />
        <Line id="test-port" fault={badPort ? t("error.badPort") : ""} caption={t("test.port")} value={question.port} onChange={(port) => put({ port })} />
        <Pick
          id="test-protocol"
          caption={t("rules.protocol")}
          value={question.protocol}
          onChange={(protocol) => put({ protocol: protocol === "udp" ? "udp" : "tcp" })}
        >
          <option value="tcp">TCP</option>
          <option value="udp">UDP</option>
        </Pick>
        {xray && xray.inbounds.length > 0 && <Pick id="test-inbound" caption={t("rules.inbounds")} value={inbound}
          onChange={(value) => { setInbound(value); setXrayClient(""); live.reset(); test.reset() }}>
          <option value="">{t("xrayRouting.awg")}</option>
          {xray.inbounds.map((one) => <option key={one.id} value={one.id}>{one.name}</option>)}
        </Pick>}
        {inbound === "" ? <Pick id="test-client" caption={t("test.client")} value={question.client} onChange={(client) => put({ client })}>
          <option value="">{t("rules.pick")}</option>
          {(clients.data ?? []).map((one) => (
            <option key={one.id} value={one.name}>
              {one.name}
            </option>
          ))}
        </Pick> : <Pick id="test-xray-client" caption={t("test.client")} value={xrayClient} onChange={(value) => { setXrayClient(value); live.reset() }}>
          <option value="">{t("rules.pick")}</option>
          {(xray?.clients ?? []).filter((one) => one.inboundIds?.includes(inbound))
            .map((one) => <option key={one.id} value={one.id}>{one.name}</option>)}
        </Pick>}
        <Line
          id="test-source-port"
          fault={badSourcePort ? t("error.badPort") : ""}
          caption={t("test.sourcePort")}
          value={question.sourcePort}
          onChange={(sourcePort) => put({ sourcePort })}
        />
        <div className="flex justify-end sm:col-span-2 lg:col-span-6">
          <button type="submit" disabled={test.isPending || live.isPending || badPort || badSourcePort || question.target.trim().length === 0} className={primary}>
            {test.isPending || live.isPending ? t("test.busy") : t("test.run")}
          </button>
        </div>
      </form>

      {inbound === "" && test.error !== null && <div className="text-sm text-alarm"><RequestProblem error={test.error} /></div>}

      {inbound === "" && test.data && <Answer answer={test.data} client={test.variables?.client} places={places} may={may} t={t} />}
      {inbound !== "" && live.error !== null && <div className="text-sm text-alarm"><RequestProblem error={live.error} /></div>}
      {inbound !== "" && live.data && <>
        <CoreAnswer answer={live.data} t={t} />
        <Answer answer={live.data.forecast} client={live.data.client} places={places} may={may} t={t} xray />
      </>}
    </div>
  )
}

function CoreAnswer({ answer, t }: { answer: XrayTestAnswer; t: Text }) {
  const state = {
    applied: "xrayRouting.applied", disabled: "xrayRouting.inactive", removal: "xrayRouting.inactive",
    pending: "xrayRouting.pending", failed: "xrayRouting.failed", incompatible: "xrayRouting.incompatibleState",
  } as const
  const diverged = answer.syncState !== "applied" && answer.syncState !== "disabled"
  const title = answer.verdict === "default" ? t("xrayRouting.default")
    : answer.verdict === "held" ? t("test.probeHeld")
    : answer.verdict === "out" && !answer.selected ? t("test.probeUnknown")
    : t(`test.${answer.verdict}`, { name: answer.selected })
  return <div className={`space-y-2 wrap-anywhere p-4.5 ${card}`}>
    <div className="text-sm text-muted">{t("xrayRouting.live")} · {answer.inbound}{answer.client && ` · ${answer.client}`}</div>
    <div className="text-lg font-semibold">{title}</div>
    {answer.balancers.length > 0 && <div>{answer.balancers.join(", ")}</div>}
    <div className={`text-sm ${diverged ? "text-warn" : "text-muted"}`}>
      {diverged && <Link to="/routing/xray" className="text-brand-ink">{t("test.revisionDiff")} </Link>}
      {t(state[answer.syncState])}
    </div>
  </div>
}

function Answer({
  answer,
  client,
  xray = false,
  places,
  may,
  t,
}: {
  answer: RouteAnswer
  client?: string
  xray?: boolean
  places: Map<number, number>
  may: boolean
  t: Text
}) {
  const selection = answer.exit?.selection
  const noRule = xray && answer.rule === null && answer.verdict === "host"
  return (
    <>
      <div className={`flex flex-col gap-4 p-4.5 ${card}`}>
        <div className="text-sm text-muted">{t(xray ? "test.sharedForecast" : "test.awgForecast")}</div>
        <div className="wrap-anywhere">
          <div className={`text-lg font-semibold ${tone(answer)}`}>{noRule ? t("test.noRule") : verdict(answer, t)}</div>
          {answer.verdict === "held" && <p className="mt-1 text-sm text-body">{t("test.heldHelp")}</p>}
          {answer.verdict === "guard" && <p className="mt-1 text-sm text-body">{t("test.guardHelp")}</p>}
        </div>

        <dl className="grid grid-cols-[minmax(0,9rem)_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm">
          <dt className="text-muted">{t("test.rule")}</dt>
          <dd className="min-w-0 text-body">
            <RuleName id={answer.rule?.id ?? null} name={answer.rule?.name ?? ""} places={places} may={may} t={t} />
          </dd>

          {answer.exit && (
            <>
              <dt className="text-muted">{t("rules.outbound")}</dt>
              <dd className="min-w-0 text-body">
                {answer.exit.name}
                {answer.exit.isGroup && (
                  <span className="ml-1.5 rounded bg-chip px-1.5 py-0.5 text-xs text-chip-ink">
                    {t(balanceLabel(answer.exit.strategy))}
                  </span>
                )}
                {selection && <div className="mt-1 text-sm text-muted">{t(selectionKey(selection))}</div>}
                {answer.exit.members.length > 0 && (
                  <ul className="mt-1.5 flex flex-col gap-1">
                    {answer.exit.members.map((member) => (
                      <li key={member.name} className="flex gap-2">
                        <span>{member.name}</span>
                        <span className={member.carries ? "text-good" : "text-muted"}>{t(standing(member, selection))}</span>
                      </li>
                    ))}
                  </ul>
                )}
              </dd>
            </>
          )}

          {client && <>
            <dt className="text-muted">{t("test.client")}</dt>
            <dd className="min-w-0 wrap-anywhere text-body">{client}</dd>
          </>}
          {answer.resolver && <>
            <dt className="text-muted">DNS</dt>
            <dd className="min-w-0 text-body">
              {t(answer.resolver === "panel" ? "test.panelDns" : answer.resolver === "system" ? "dns.system" : "test.xrayDns")}
            </dd>
          </>}
          <dt className="text-muted">{t("test.addresses")}</dt>
          <dd className="min-w-0 wrap-anywhere text-body">
            {answer.addresses.length > 0 ? answer.addresses.join(", ") : t(xray ? "test.noReportedIp" : "test.unresolved")}
          </dd>

          {answer.inbound.length > 0 && (
            <>
              <dt className="text-muted">{t("rules.inbounds")}</dt>
              <dd className="min-w-0 text-body">{answer.inbound}</dd>
            </>
          )}

          {answer.sources.length > 0 && (
            <>
              <dt className="text-muted">{t("rules.sources")}</dt>
              <dd className="min-w-0 break-all text-body">{answer.sources.join(", ")}</dd>
            </>
          )}
        </dl>
      </div>

      {answer.steps.length > 0 && (
        <div className={`overflow-x-auto ${card}`}>
          <table className="w-full min-w-[40rem] table-fixed text-left text-sm">
            <colgroup>
              <col className="w-14" />
              <col className="w-60" />
              <col className="w-32" />
              <col />
            </colgroup>
            <thead className="text-xs text-faint">
              <tr>
                <th className="px-4 py-2.5 font-normal">#</th>
                <th className="px-4 py-2.5 font-normal">{t("rules.name")}</th>
                <th className="px-4 py-2.5 font-normal">{t("test.outcome")}</th>
                <th className="px-4 py-2.5 font-normal">{t("test.why")}</th>
              </tr>
            </thead>
            <tbody>
              {answer.steps.map((step) => (
                <tr key={step.rule} className="border-t border-line-soft">
                  <td className="px-4 py-3 text-faint tabular-nums">{places.get(step.rule) ?? ""}</td>
                  <td className="truncate px-4 py-3 text-ink">{step.name}</td>
                  <td className={`px-4 py-3 ${step.outcome === "match" ? "text-good" : "text-muted"}`}>
                    {t(outcome(step))}
                  </td>
                  <td className="px-4 py-3 [overflow-wrap:anywhere] text-body">{why(step, t)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  )
}

function RuleName({
  id,
  name,
  places,
  may,
  t,
}: {
  id: number | null
  name: string
  places: Map<number, number>
  may: boolean
  t: Text
}) {
  if (id === null) {
    return <span className="text-muted">{t("test.noRule")}</span>
  }

  const text = `#${places.get(id) ?? ""} ${name}`

  return may ? (
    <Link to={`/routing/rules/${id}/edit`} className="hover:text-brand-ink">
      {text}
    </Link>
  ) : (
    <span>{text}</span>
  )
}

function invalidPort(text: string): boolean {
  const clean = text.trim()
  return clean !== "" && (!/^\d+$/.test(clean) || Number(clean) < 1 || Number(clean) > 65535)
}

function number(text: string): number | null {
  const value = Number(text.trim())

  return text.trim() === "" || !Number.isInteger(value) ? null : value
}

function tone(answer: RouteAnswer): string {
  if (answer.verdict === "out") {
    return "text-good"
  }

  if (answer.verdict === "host" || answer.verdict === "dns") {
    return "text-ink"
  }

  return answer.verdict === "held" ? "text-warn" : "text-alarm"
}

function verdict(answer: RouteAnswer, t: Text): string {
  switch (answer.verdict) {
    case "out":
      return t("test.out", { name: answer.exit?.name ?? answer.rule?.outbound ?? "" })
    case "host":
      return t("test.host")
    case "block":
      return t("test.block")
    case "held":
      return t("test.held", { name: answer.rule?.outbound ?? "" })
    case "dns":
      return t("test.dns")
    default:
      return t("test.guard", { guard: answer.guard === "dot" ? "DoT" : "DoH" })
  }
}

function selectionKey(value: string): TextKey {
  switch (value) {
    case "only": return "test.only"
    case "fallback": return "test.fallback"
    case "incomparable": return "test.incomparable"
    case "best": return "test.fastest"
    case "priority": return "test.first"
    case "random": return "test.random"
    case "round-robin": return "test.roundRobin"
    case "sticky-client": return "test.stickyClient"
    case "weighted": return "test.weighted"
    case "least-load": return "test.leastLoad"
    case "load-unavailable": return "balancers.loadFallback"
    default: return reason(value)
  }
}

function standing(member: RouteMember, selection?: string): TextKey {
  if (member.excluded) { return "test.memberExcluded" }
  if (member.isPicked && (selection === "random" || selection === "weighted" || selection === "round-robin" || selection === "sticky-client")) {
    return "test.candidate"
  }
  if (member.isPicked && !member.carries) { return "test.unconfirmed" }

  if (!member.isEnabled) {
    return "test.memberOff"
  }

  if (!member.carries) {
    return "test.memberDown"
  }

  return member.isPicked ? "test.memberCarries" : "test.memberSpare"
}

function outcome(step: RouteStep): TextKey {
  if (step.outcome === "match") {
    return "test.match"
  }

  return step.outcome === "skip" ? "test.skip" : "test.miss"
}

function why(step: RouteStep, t: Text): string {
  switch (step.reason) {
    case "range":
      return t("test.byRange", { detail: step.detail })
    case "name":
      return t("test.byName", { detail: step.detail })
    case "resolved":
      return t("test.byResolved", { detail: step.detail })
    case "any":
      return t("test.byAny")
    case "target":
      return t("test.missTarget")
    case "inbound":
      return t("test.missInbound")
    case "source":
      return t("test.missSource")
    case "sniffed-protocol":
      return t("test.noPayload")
    case "protocol":
      return t("test.missProtocol")
    case "port":
      return t("test.missPort")
    case "source-port":
      return t("test.missSourcePort")
    case "off":
      return t("rules.off")
    default:
      return t(reason(step.reason))
  }
}
