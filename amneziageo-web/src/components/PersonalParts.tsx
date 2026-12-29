import type { ReactNode } from "react"
import { Link } from "react-router-dom"
import type { AccessTemplate, Directory, Endpoint, Profile, Selection, Target } from "@/api/personal"
import { endpointOf } from "@/components/personal"
import { useText } from "@/i18n"
import type { Text } from "@/i18n"

export function Protocol({ protocol, count }: { protocol: Target["protocol"]; count?: number }) {
  const style = protocol === "awg" ? "bg-chip text-chip-ink" : "bg-good-soft text-good"
  return <span className={`inline-flex rounded-md px-2 py-1 text-xs font-medium whitespace-nowrap ${style}`}>
    {protocol === "awg" ? "AWG" : "Xray"}{count !== undefined && ` · ${count}`}
  </span>
}

export function ProfileTypes({ items }: { items: Selection[] }) {
  const awg = items.filter((item) => item.protocol === "awg").length
  const xray = items.length - awg
  return <span className="flex flex-wrap gap-1">
    {awg > 0 && <Protocol protocol="awg" count={awg} />}
    {xray > 0 && <Protocol protocol="xray" count={xray} />}
    {items.length === 0 && "—"}
  </span>
}

export function Arrow() {
  return <svg className="size-4 shrink-0 text-brand-ink" viewBox="0 0 16 16" fill="none" stroke="currentColor"
    strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden>
    <path d="M6 3.5 10.5 8 6 12.5" />
  </svg>
}

export function Visit({ to, title, detail, children }: {
  to: string; title: string; detail?: string; children?: ReactNode
}) {
  return <Link to={to} className="flex flex-wrap items-center justify-between gap-2 px-4 py-3.5 hover:bg-hover">
    <span className="min-w-0 grow basis-36 wrap-anywhere">
      <span className="font-medium text-ink">{title}</span>
      {detail && <span className="mt-1 block text-xs text-muted">{detail}</span>}
    </span>
    <span className="flex min-w-0 items-center gap-1 text-brand-ink">
      <span className="min-w-0 wrap-anywhere">{children}</span><Arrow />
    </span>
  </Link>
}

export function TemplateName({ template }: { template: AccessTemplate }) {
  const t = useText()
  return <>{template.id === null ? t("clients.noTemplate") : template.name}</>
}

export function EndpointLabel({ item, withServer = true, name }: { item: Endpoint; withServer?: boolean; name?: string | null }) {
  return <span className="min-w-0 grow wrap-anywhere">
    <strong className="font-medium text-ink">{name || item.name}</strong>
    <span className="mt-0.5 block text-xs text-muted">
      {[withServer && item.server, name && name !== item.name && item.name, item.transport].filter(Boolean).join(" · ")}
    </span>
  </span>
}

export function Priority({ value }: { value: number | null }) {
  const t = useText()
  return <>{value === null ? t("personal.neutral") : value === 0 ? t("personal.main") : t("personal.backup", { number: value })}</>
}

export function ProfileRow({ interfaces, item, name, children }: {
  interfaces: Directory["interfaces"]; item: Target; name?: string | null; children?: ReactNode
}) {
  const endpoint = endpointOf(interfaces, item)
  return <div className="flex flex-wrap items-center gap-x-3 gap-y-1.5 px-4 py-3 text-sm">
    <div className="flex min-w-0 grow basis-44 items-center gap-2">
      <EndpointLabel item={endpoint} name={name} />
      <Protocol protocol={item.protocol} />
    </div>
    {children}
  </div>
}

export function ProfileStatus({ profile }: { profile: Profile }) {
  const t = useText()
  return <span className="flex flex-wrap items-center gap-2 text-xs">
    {profile.active && <span className="text-good">{t("personal.active")}</span>}
    <span className={profile.retiring || profile.action !== "keep" || (profile.allowed && !profile.available) ? "text-warn" : "text-muted"}>
      {profileStatus(t, profile)}
    </span>
  </span>
}

function profileStatus(t: Text, profile: Profile) {
  if (profile.retiring || profile.action === "revoke") return t("personal.pendingRevoke")
  if (profile.action === "create") return t("personal.pendingCreate")
  if (profile.action === "update") return t("personal.pendingUpdate")
  if (!profile.allowed) return t("personal.revoked")
  if (!profile.available) return t("personal.offlineInput")
  return profile.provisioned ? t("personal.ready") : t("personal.waiting")
}
