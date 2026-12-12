import { Link } from "react-router-dom"
import type { FederationRole } from "@/api/federation"
import { secondary } from "@/components/styles"
import { useMayPair } from "@/components/useServerEntry"
import { useText } from "@/i18n"

export function AddServer({ role }: { role: FederationRole }) {
  const t = useText()
  const may = useMayPair()
  return may && <Link className={`inline-flex items-center justify-center text-center ${secondary}`}
    to={`/settings/servers/new?role=${role}`}>{t("servers.add")}</Link>
}

export function OpenPanel({ address }: { address: string }) {
  const t = useText()
  if (!URL.canParse(address)) { return null }
  const link = new URL(address)
  if (link.protocol !== "https:" || link.username || link.password || link.search || link.hash) { return null }
  return <a href={link.href} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer"
    className="inline-flex shrink-0 items-center gap-1 text-sm font-medium text-brand-ink hover:underline">
    {t("servers.open")}
    <svg aria-hidden="true" viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth="1.5" className="size-3.5">
      <path d="M6 3H3v10h10v-3M8 3h5v5M13 3 6 10" />
    </svg>
  </a>
}
