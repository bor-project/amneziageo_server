import { Link } from "react-router-dom"
import { complaint } from "@/api/auth"
import { useComponents } from "@/api/components"
import { scopes } from "@/api/scopes"
import { ComponentStatus } from "@/components/ComponentStatus"
import { Caret, Glyph } from "@/components/Glyph"
import { settingsBlocks } from "@/components/menu"
import { card } from "@/components/styles"
import { useText } from "@/i18n"
import { holds } from "@/store/authSlice"
import { useAppSelector } from "@/store/hooks"
import { spotIn, useSpots } from "@/store/spots"

export function SettingsCatalog() {
  const t = useText()
  const user = useAppSelector((state) => state.auth.user)
  const spots = useSpots()
  const mayRead = holds(user, scopes.readState)
  const catalog = useComponents(mayRead)
  const blocks = settingsBlocks
    .map((block) => block
      .map(({ label, items }) => ({
        label,
        items: items.filter((item) =>
          holds(user, item.scope) && (item.component === undefined || catalog.data?.[item.component]?.installed)),
      }))
      .filter(({ items }) => items.length > 0))
    .filter((block) => block.length > 0)

  return (
    <div className="mt-4 grid gap-4 sm:grid-cols-2">
      {mayRead && catalog.error !== null && (
        <div className="text-sm text-alarm sm:col-span-2" role="alert">
          {t(complaint(catalog.error))}
        </div>
      )}
      {blocks.map((block) => (
        <div key={block[0].label} className="flex min-w-0 flex-col gap-4">
          {block.map(({ label, items }) => (
            <section key={label} aria-labelledby={label} className={`min-w-0 p-3 sm:last:grow ${card}`}>
              <h2 id={label} className="px-2 pb-2 pt-1 text-sm font-semibold text-ink">
                {t(label)}
              </h2>
              <ul>
                {items.map((item) => (
                  <li key={item.to}>
                    <Link
                      to={spotIn(spots, item.to)}
                      className="flex min-h-10 items-center gap-2.5 rounded-lg px-2 py-2 text-sm text-ink hover:bg-active"
                    >
                      <Glyph name={item.icon} className="size-[18px] shrink-0 text-muted" />
                      <span className="min-w-0 flex-1">{t(item.label)}</span>
                      {item.component !== undefined && (
                        <span className="text-xs">
                          <ComponentStatus state={catalog.error === null
                            ? catalog.data?.[item.component]?.state ?? "unknown"
                            : "unknown"} />
                        </span>
                      )}
                      <Caret open={false} />
                    </Link>
                  </li>
                ))}
              </ul>
            </section>
          ))}
        </div>
      ))}
    </div>
  )
}
