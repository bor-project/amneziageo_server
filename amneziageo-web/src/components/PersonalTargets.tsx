import { useRefreshInterfaces } from "@/api/personal"
import type { Endpoint, Selection, Target } from "@/api/personal"
import { Glyph } from "@/components/Glyph"
import { type adoptedProfiles, byPriority, choicesByServer, endpointOf, nextBackup, selected, targetKey } from "@/components/personal"
import { EndpointLabel, ProfileRow, Protocol } from "@/components/PersonalParts"
import { RequestProblem } from "@/components/RequestProblem"
import { card, field, tool } from "@/components/styles"
import { useText } from "@/i18n"

export function PersonalTargets({ interfaces, original, selection, inherited, assigned, manual = [], onChange, readOnly }: {
  interfaces: Endpoint[]
  original: Selection[]
  selection: Selection[]
  inherited?: Selection[]
  assigned?: ReturnType<typeof adoptedProfiles>
  manual?: Selection[]
  onChange: (item: Target, rank: number | null | undefined, manual?: boolean) => void
  readOnly?: boolean
}) {
  const t = useText()
  const refresh = useRefreshInterfaces()
  const groups = choicesByServer(interfaces, [...original, ...(inherited ?? []), ...selection])
  const total = groups.reduce((count, items) => count + items.length, 0)
  const all = [...selection, ...manual]
  const ranks = new Set(Array.from({ length: all.length }, (_, i) => i))
  for (const choice of all) {
    if (choice.priority === null) continue
    ranks.add(choice.priority)
  }
  const options = [...ranks].sort((a, b) => a - b)
  const backup = nextBackup(all)

  function priority(item: Endpoint, choice: Selection, manualOnly = false) {
    return <select className={field} disabled={readOnly}
      aria-label={t("personal.priority", { name: `${item.name} · ${item.server}` })} value={choice.priority ?? ""}
      onChange={(event) => onChange(item, event.target.value === "" ? null : Number(event.target.value), manualOnly)}>
      {options.map((rank) => <option key={rank} value={rank}>
        {rank === 0 ? t("personal.main") : t("personal.backup", { number: rank })}
      </option>)}
      <option value="">{t("personal.neutral")}</option>
    </select>
  }

  return <section className="space-y-3">
    {manual.length > 0 && <div className={`divide-y divide-line overflow-hidden text-sm ${card}`}>
      <h2 className="bg-hover px-4 py-3 font-semibold">{t("adoption.assigned")}</h2>
      {byPriority(manual).map((choice) => {
        const members = assigned?.filter(({ profile }) => targetKey(profile) === targetKey(choice))
        const item = endpointOf(interfaces, choice)
        return <ProfileRow key={targetKey(choice)} item={choice} interfaces={interfaces}>
          <span className="min-w-0 wrap-anywhere text-xs text-muted">
            {members?.map(({ device, profile }) => [device.name, profile.name].filter(Boolean).join(" · ")).join(", ")}
          </span>
          <div className="w-full sm:w-48">{priority(item, choice, true)}</div>
        </ProfileRow>
      })}
    </div>}
    <div className="flex flex-wrap items-center justify-between gap-2">
      <div className="flex flex-wrap items-center gap-2">
        <h2 className="font-semibold">{t("personal.interfaces")}</h2>
        {!readOnly && <button type="button" className={tool} aria-busy={refresh.isPending}
          disabled={refresh.isPending} onClick={() => refresh.mutate()}>
          <Glyph name="refresh" className={`size-3.5 ${refresh.isPending ? "motion-safe:animate-spin" : ""}`} />
          {t(refresh.isPending ? "templates.refreshing" : "personal.refreshInterfaces")}
        </button>}
      </div>
      <span className="text-sm text-muted">{t("personal.selected", { count: selection.length, total })}</span>
    </div>
    {refresh.error && <div role="alert" className="text-sm text-alarm"><RequestProblem error={refresh.error} /></div>}
    {total === 0 && <div className={`p-4 text-sm text-muted ${card}`}>{t("personal.emptyInterfaces")}</div>}
    {groups.map((entries) => {
      const first = entries[0]
      const unavailableGroup = !first.local && !entries.some((entry) => entry.available)
      return <div key={first.serverId} className={`divide-y divide-line overflow-hidden text-sm ${card}`}>
        <div className="flex flex-wrap items-center gap-2 bg-hover px-4 py-3">
          <Glyph name="server" className="size-4 shrink-0 text-brand-ink" />
          <span className="min-w-0 font-semibold wrap-anywhere">{first.server}</span>
          <span className="text-xs text-muted">{t(first.local ? "personal.local" : "personal.linked")}</span>
          {unavailableGroup && <span className="text-xs text-warn" role="status">{t("personal.emptyInterfaces")}</span>}
        </div>
        {entries.map((item) => {
          const chosen = selected(selection, item)
          const assignedChoice = selected(manual, item)
          const provided = inherited && selected(inherited, item)
          const saved = selected(original, item)
          const unavailable = !item.available && !chosen && !saved
          const changed = inherited && provided?.priority !== chosen?.priority
          return <div key={targetKey(item)} className="grid items-center gap-2 px-4 py-3 sm:grid-cols-[minmax(0,1fr)_12rem]">
            <div className="flex min-w-0 flex-wrap items-center gap-2">
              <label className="flex min-w-0 grow basis-36 items-center gap-3">
                <input type="checkbox" className="size-4 shrink-0 accent-brand"
                  aria-label={assignedChoice && `${t("personal.allDevices")} · ${item.name} · ${item.server}`}
                  checked={!!chosen} disabled={readOnly || unavailable}
                  onChange={(event) => {
                    const restored = assignedChoice ?? (item.available ? provided ?? saved : saved)
                    onChange(item, event.target.checked ? restored?.priority ?? null : undefined)
                  }} />
                <EndpointLabel item={item} withServer={false} />
              </label>
              <Protocol protocol={item.protocol} />
              {changed && <span className="text-xs text-brand-ink">{t(chosen ? "personal.custom" : "personal.excluded")}</span>}
              {!unavailableGroup && !item.available && <span className="text-xs text-warn">{t("personal.notAvailable")}</span>}
            </div>
            {chosen ? priority(item, chosen) : assignedChoice ? (
              <span className="text-xs text-muted">{t("personal.allDevices")}</span>
            ) : !readOnly && item.available && (
              <button type="button" className={`justify-center ${tool}`}
                aria-label={`${t("personal.addBackup")} · ${item.name} · ${item.server}`}
                onClick={() => onChange(item, backup)}>{t("personal.addBackup")}</button>
            )}
          </div>
        })}
      </div>
    })}
  </section>
}
