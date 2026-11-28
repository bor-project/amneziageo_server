import { useState } from "react"
import type { ClipboardEvent, KeyboardEvent } from "react"
import { useGeoEntries, useGeoKeys } from "@/api/geo"
import type { GeoKeys } from "@/api/geo"
import type { TemplatePart } from "@/api/templates"
import { Caret } from "@/components/Glyph"
import { TextBlock } from "@/components/TextBlock"
import { card, field } from "@/components/styles"
import { useText } from "@/i18n"
import type { Text, TextKey } from "@/i18n"

const offered = 8

const appKinds = ["path", "dir", "name", "svc", "pkg"]

export function EntryList({
  id,
  value,
  parts,
  placeholder,
  onChange,
  standIns = false,
  apps = false,
  routing = false,
}: {
  id: string
  value: string[]
  parts?: TemplatePart[]
  placeholder: string
  onChange: (value: string[]) => void
  standIns?: boolean
  apps?: boolean
  routing?: boolean
}) {
  const t = useText()
  const keys = useGeoKeys()
  const [text, setText] = useState("")
  const [focused, setFocused] = useState(false)
  const [open, setOpen] = useState<string | null>(null)
  const [refused, setRefused] = useState<string[]>([])
  const query = text.trim().toLowerCase()
  const read = routing ? routeTarget : (one: string) => entry(one, apps)
  const keyOf = (one: string) => routing ? one.toLowerCase() : one
  const listed = new Set(value.map(keyOf))
  const typed = read(text)
  const offers =
    focused && query.length > 0
      ? [
          ...(typed !== null && !listed.has(keyOf(typed)) ? [typed] : []),
          ...geoKeys(keys.data)
            .filter((one) => one.includes(query) && (typed === null || one !== keyOf(typed)) && !listed.has(one))
            .sort((a, b) => rank(a, query) - rank(b, query))
            .slice(0, offered),
        ]
      : []

  function add(found: string[], left: string[] = []) {
    const seen = new Set(listed)
    const fresh = found.filter((one) => {
      const key = keyOf(one)
      if (seen.has(key)) {
        return false
      }

      seen.add(key)
      return true
    })
    if (fresh.length > 0) {
      onChange([...value, ...fresh])
    }

    setText(left.join(", "))
    setRefused(left)
  }

  function addPieces(given: string[]) {
    const fresh: string[] = []
    const left: string[] = []
    for (const one of given) {
      const target = read(one)
      if (target === null) {
        left.push(one)
      } else {
        fresh.push(target)
      }
    }
    add(fresh, left)
  }

  function paste(event: ClipboardEvent<HTMLInputElement>) {
    const given = pieces(event.clipboardData.getData("text"), apps)
    const { selectionStart, selectionEnd } = event.currentTarget
    if (given.length < 2 || selectionStart !== 0 || selectionEnd !== text.length) {
      return
    }

    event.preventDefault()
    addPieces(given)
  }

  function press(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key !== "Enter") {
      return
    }

    event.preventDefault()
    const given = pieces(text, apps)
    if (given.length > 1) {
      addPieces(given)
      return
    }

    const first = routing && typed !== null ? typed : offers[0]
    if (first !== undefined) {
      add([first])
    } else if (given.length === 1) {
      setRefused(given)
    }
  }

  return (
    <div>
      <div className="relative">
        <input
          id={id}
          value={text}
          placeholder={placeholder}
          onChange={(e) => {
            setText(e.target.value)
            setRefused([])
          }}
          onKeyDown={press}
          onPaste={routing ? paste : undefined}
          onFocus={() => setFocused(true)}
          onBlur={() => setFocused(false)}
          className={field}
        />
        {offers.length > 0 && (
          <div className={`absolute z-40 mt-1 flex w-full flex-col py-1 shadow-lg ${card}`}>
            {offers.map((one) => (
              <button
                key={one}
                type="button"
                onMouseDown={(e) => e.preventDefault()}
                onClick={() => add([one])}
                className="flex items-center justify-between gap-3 px-3 py-2 text-left text-sm text-ink hover:bg-hover"
              >
                <span className="truncate font-mono">{one}</span>
                <span className="shrink-0 text-xs text-muted">{t(badge(one))}</span>
              </button>
            ))}
          </div>
        )}
      </div>

      {refused.length > 0 && (
        <div className="mt-1 text-xs text-alarm">{t("templates.notAccepted", { pieces: refused.join(", ") })}</div>
      )}

      {value.length > 0 && (
        <div className="mt-2 max-h-72 overflow-y-auto rounded border border-line">
          {value.map((one) => (
            <div key={one} className="border-b border-line last:border-b-0">
              <div className="flex items-center gap-3 px-3 py-1.5 text-sm">
                <span className="w-16 shrink-0 text-xs text-muted">{t(badge(one))}</span>
                <span className="min-w-0 flex-1 truncate font-mono text-ink">{one}</span>
                {standIns && named(one) ? (
                  <span className="shrink-0 rounded-md bg-active px-1.5 py-0.5 text-xs text-brand-ink">
                    {t("templates.standIn")}
                  </span>
                ) : (
                  <span className="shrink-0 text-xs text-muted">{held(parts, one)?.total}</span>
                )}
                {(routing ? geo(one) : !program(one)) && (
                  <button
                    type="button"
                    title={t("templates.showEntries")}
                    aria-label={t("templates.showEntries")}
                    onClick={() => setOpen(open === one ? null : one)}
                    className="px-1 text-muted hover:text-brand-ink"
                  >
                    <Caret open={open === one} />
                  </button>
                )}
                <button
                  type="button"
                  title={t("templates.remove")}
                  aria-label={t("templates.remove")}
                  onClick={() => onChange(value.filter((other) => other !== one))}
                  className="px-1 text-muted hover:text-alarm"
                >
                  &times;
                </button>
              </div>
              {open === one && <Inside token={one} part={held(parts, one)} />}
            </div>
          ))}
        </div>
      )}
    </div>
  )
}

function Inside({ token, part }: { token: string; part: TemplatePart | undefined }) {
  const t = useText()
  const inside = useGeoEntries(geo(token) ? token.toLowerCase() : null)
  const data = geo(token) ? inside.data : part && { total: part.total, entries: part.allowedIps }

  return (
    <div className="px-3 pb-2">
      <div className="text-xs text-muted">
        {data === undefined ? t("templates.loading") : summary(t, geo(token), data.total, data.entries.length)}
      </div>
      {data !== undefined && data.entries.length > 0 && (
        <TextBlock className="mt-1 max-h-40 overflow-auto rounded bg-canvas p-2 text-xs text-ink">{data.entries.join("\n")}</TextBlock>
      )}
    </div>
  )
}

function summary(t: Text, category: boolean, total: number, shown: number): string {
  if (total === 0) {
    return category ? t("templates.noEntries") : t("templates.noAddresses")
  }

  if (shown < total) {
    return category
      ? t("templates.entriesShown", { shown: String(shown), total: String(total) })
      : t("templates.addressesShown", { shown: String(shown), total: String(total) })
  }

  return category
    ? t("templates.entriesCount", { count: String(total) })
    : t("templates.addressesCount", { count: String(total) })
}

function held(parts: TemplatePart[] | undefined, token: string): TemplatePart | undefined {
  return parts?.find((one) => one.entry === token)
}

// The lines of a pasted text: a program in a line ends only where another entry follows a comma, the rest of the line
// splits at spaces and commas.
function pieces(text: string, apps: boolean): string[] {
  return text
    .split(/[\n;]+/)
    .flatMap((line) => (apps ? appPieces(line) : [line]))
    .flatMap((piece) => (apps && /^\s*app:/i.test(piece) ? [piece] : piece.split(/[\s,]+/)))
    .filter(Boolean)
}

// The pieces of a line: a program runs from its app: to a comma another entry follows, the text around the programs
// stays as it is.
function appPieces(line: string): string[] {
  const result: string[] = []
  let start = 0
  let program = false
  for (let at = 0; at < line.length; at++) {
    if (!program) {
      if (/^app:/i.test(line.slice(at, at + 4)) && (at === 0 || /[\s,]/.test(line[at - 1] ?? ""))) {
        result.push(line.slice(start, at))
        start = at
        program = true
      }

      continue
    }

    if (line[at] !== ",") {
      continue
    }

    const next = line.indexOf(",", at + 1)
    if (startsEntry(line.slice(at + 1, next < 0 ? line.length : next))) {
      result.push(line.slice(start, at))
      start = at + 1
      program = false
    }
  }

  result.push(line.slice(start))
  return result.map((piece) => piece.replace(/^[\s,]+|[\s,]+$/g, "")).filter((piece) => piece.length > 0)
}

// Whether a text starts another entry: one led by its kind, or an address, a network or a domain with a dot.
function startsEntry(text: string): boolean {
  const body = text.trim()
  if (/^(app|geoip|geosite|domain|cidr):/i.test(body)) {
    return true
  }

  const word = body.split(/\s+/)[0] ?? ""
  return /[.:]/.test(word) && entry(word) !== null
}

// A program as the list keeps it: app:<name> or app:<kind>=<value>.
function app(text: string): string | null {
  const body = text.trim().replace(/^app:/i, "").trim()
  if (body.length === 0 || body.length > 260 || /[|\p{Cc}]/u.test(body)) {
    return null
  }

  const equals = body.indexOf("=")
  if (equals < 0) {
    return `app:${body}`
  }

  const kind = body.slice(0, equals).trim().toLowerCase()
  const value = body.slice(equals + 1).trim()

  return equals > 0 && value.length > 0 && appKinds.includes(kind) ? `app:${kind}=${value}` : null
}

function entry(text: string, apps = false): string | null {
  if (/^\s*app:/i.test(text)) {
    return apps ? app(text) : null
  }

  const body = host(text.trim().replace(/^(domain|cidr):/i, "").trim())
  if (body.length === 0) {
    return null
  }

  if (/^(geoip|geosite):[a-z0-9._-]{1,64}$/i.test(body)) {
    return body.toLowerCase()
  }

  if (/^[\d.]+(\/\d{1,2})?$/.test(body) || (body.includes(":") && /^[\da-f:.]+(\/\d{1,3})?$/i.test(body))) {
    return `cidr:${body}`
  }

  return /^[\p{L}\p{N}_-]+(\.[\p{L}\p{N}_-]+)+$/u.test(body) ? `domain:${body.toLowerCase()}` : null
}

function host(text: string): string {
  const scheme = text.indexOf("://")
  if (scheme < 0) {
    return text
  }

  const rest = text.slice(scheme + 3)
  const cut = rest.search(/[/?#:]/)

  return cut < 0 ? rest : rest.slice(0, cut)
}

function routeTarget(text: string): string | null {
  const body = text.trim()
  if (/^(geoip|geosite|domain|cidr|keyword):[^\s,;]+$/i.test(body)) {
    return body
  }

  if (/^(?:0x[\da-f]+|[\d.]+)(?:\/\+?\d+)?$/i.test(body)
    || (body.includes(":") && /^[\da-f:.]+(?:%[\w.-]+)?(?:\/\+?\d+)?$/i.test(body))) {
    return body
  }

  return body.includes(".") && /^[\p{L}\p{N}_-][\p{L}\p{N}_.-]*[\p{L}\p{N}_-]$/u.test(body) ? body : null
}

function badge(one: string): TextKey {
  one = one.toLowerCase()
  if (program(one)) {
    return "templates.kindApp"
  }

  if (one.startsWith("geoip:")) {
    return "templates.kindGeoIp"
  }

  if (one.startsWith("geosite:")) {
    return "templates.kindGeoSite"
  }

  if (one.startsWith("domain:")) {
    return "templates.kindDomain"
  }

  if (one.startsWith("keyword:")) {
    return "templates.kindKeyword"
  }

  const body = one.replace(/^cidr:/, "")
  if (body.includes("/")) {
    return "templates.kindNetwork"
  }

  return /^[\d.]+$/.test(body) || body.includes(":") ? "templates.kindAddress" : "templates.kindDomain"
}

function geo(one: string): boolean {
  return /^(geoip|geosite):/i.test(one)
}

function program(one: string): boolean {
  return one.startsWith("app:")
}

function named(one: string): boolean {
  return one.startsWith("geosite:") || one.startsWith("domain:")
}

function geoKeys(keys: GeoKeys | undefined): string[] {
  return [
    ...(keys?.countries ?? []).map((one) => `geoip:${one.toLowerCase()}`),
    ...(keys?.categories ?? []).map((one) => `geosite:${one.toLowerCase()}`),
  ]
}

function rank(one: string, query: string): number {
  const code = one.slice(one.indexOf(":") + 1)
  if (one === query || code === query) {
    return 0
  }

  return code.startsWith(query) || one.startsWith(query) ? 1 : 2
}
