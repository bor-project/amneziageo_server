import type { ServerSummary } from "@/api/federation"
import { federationLinkState } from "@/components/federationWords"
import { useText } from "@/i18n"

export function LinkStatus({ peer }: { peer: ServerSummary }) {
  const t = useText()
  const state = federationLinkState(peer)
  return <span className={state.color}>{t(state.text)}</span>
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
