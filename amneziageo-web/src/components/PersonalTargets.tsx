import type { Endpoint, Selection, Target } from "@/api/personal"
import { Glyph } from "@/components/Glyph"
import { choicesByServer, selected, targetKey } from "@/components/personal"
import { EndpointLabel, Protocol } from "@/components/PersonalParts"
import { card, field } from "@/components/styles"
import { useText } from "@/i18n"

export function PersonalTargets({ interfaces, original, selection, inherited, onChange, readOnly }: {
  interfaces: Endpoint[]
  original: Selection[]
  selection: Selection[]
  inherited?: Selection[]
  onChange: (item: Target, rank: number | null | undefined) => void
  readOnly?: boolean
}) {
  const t = useText()
  const groups = choicesByServer(interfaces, [...original, ...(inherited ?? []), ...selection])
  const total = groups.reduce((count, items) => count + items.length, 0)
  const ranks = new Set(Array.from({ length: selection.length }, (_, i) => i))
  const locked = new Set<number>()
  for (const choice of selection) {
    if (choice.priority === null) continue
    ranks.add(choice.priority)
    if (!interfaces.some((row) => row.available && targetKey(row) === targetKey(choice))) locked.add(choice.priority)
  }

  return <section className="space-y-3">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h2 className="font-semibold">{t("personal.interfaces")}</h2>
      <span className="text-sm text-muted">{t("personal.selected", { count: selection.length, total })}</span>
    </div>
    {total === 0 && <div className={`p-4 text-sm text-muted ${card}`}>{t("personal.emptyInterfaces")}</div>}
    {groups.map((entries) => {
      const first = entries[0]
      return <div key={first.serverId} className={`divide-y divide-line overflow-hidden text-sm ${card}`}>
        <div className="flex flex-wrap items-center gap-2 bg-hover px-4 py-3">
          <Glyph name="server" className="size-4 shrink-0 text-brand-ink" />
          <span className="min-w-0 font-semibold wrap-anywhere">{first.server}</span>
          <span className="text-xs text-muted">{t(first.local ? "personal.local" : "personal.linked")}</span>
        </div>
        {entries.map((item) => {
          const chosen = selected(selection, item)
          const provided = inherited && selected(inherited, item)
          const saved = selected(original, item)
          const unavailable = !item.available && !chosen && !saved
          const changed = inherited && provided?.priority !== chosen?.priority
          return <div key={targetKey(item)} className="grid items-center gap-2 px-4 py-3 sm:grid-cols-[minmax(0,1fr)_12rem]">
            <div className="flex min-w-0 flex-wrap items-center gap-2">
              <label className="flex min-w-0 grow basis-36 items-center gap-3">
                <input type="checkbox" className="size-4 shrink-0 accent-brand"
                  checked={!!chosen} disabled={readOnly || unavailable}
                  onChange={(event) => onChange(item, event.target.checked ? (item.available ? provided ?? saved : saved)?.priority ?? null : undefined)} />
                <EndpointLabel item={item} withServer={false} />
              </label>
              <Protocol protocol={item.protocol} />
              {changed && <span className="text-xs text-brand-ink">{t(chosen ? "personal.custom" : "personal.excluded")}</span>}
              {!item.available && <span className="text-xs text-warn">{t("personal.notAvailable")}</span>}
            </div>
            {chosen && <select className={field} disabled={readOnly || !item.available}
              aria-label={t("personal.priority", { name: item.name })} value={chosen.priority ?? ""}
              onChange={(event) => onChange(item, event.target.value === "" ? null : Number(event.target.value))}>
              {[...ranks].sort((a, b) => a - b).map((rank) => <option key={rank} value={rank} disabled={locked.has(rank)}>
                {rank === 0 ? t("personal.main") : t("personal.backup", { number: rank })}
              </option>)}
              <option value="">{t("personal.neutral")}</option>
            </select>}
          </div>
        })}
      </div>
    })}
  </section>
}
