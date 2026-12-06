import { useId, useRef, useState } from "react"
import { complaint } from "@/api/auth"
import { issueFederationRecovery, useFederationRecoveryOptions } from "@/api/federation"
import type { FederationRecoveryOption } from "@/api/federation"
import { Dialog } from "@/components/Dialog"
import { Glyph } from "@/components/Glyph"
import { federationRoles } from "@/components/federationWords"
import { card, field, label, primary, secondary, tool } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"

const validChallenge = /^[A-Za-z0-9_-]{43}$/

interface RecoveryApproval {
  profile: FederationRecoveryOption
  challenge: string
}

export function FederationRecoveryCard({ serverId }: { serverId: string }) {
  const t = useText()
  const language = useLanguage()
  const id = useId()
  const options = useFederationRecoveryOptions(serverId)
  const [picked, setPicked] = useState("")
  const [filter, setFilter] = useState("")
  const [challenge, setChallenge] = useState("")
  const [approval, setApproval] = useState<RecoveryApproval | null>(null)
  const [issued, setIssued] = useState<Awaited<ReturnType<typeof issueFederationRecovery>> | null>(null)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)

  const recoveryPage = new URL("api/federation/recovery", document.baseURI)
  const stored = options.data ?? []
  const selected = stored.find((item) => optionKey(item) === picked)
  const term = filter.trim().toLocaleLowerCase()
  const choices = stored.filter((item) => item === selected || !term || profileLabel(item).toLocaleLowerCase().includes(term))
  const ready = selected !== undefined && validChallenge.test(challenge.trim())
  const issuedPage = new URL(issued?.recoveryPath ?? recoveryPage.href, recoveryPage)
  const address = issuedPage.origin === recoveryPage.origin ? issuedPage.href : recoveryPage.href

  function profileLabel(item: FederationRecoveryOption) {
    return [
      t(federationRoles[item.role]),
      item.memberId === null ? null : t("federation.recoveryMember", { id: item.memberId }),
      item.host,
      item.clientPublicKey,
    ].filter(Boolean).join(" · ")
  }

  async function issue() {
    if (approval === null || pending) { return }
    setPending(true)
    setError(null)
    try {
      const result = await issueFederationRecovery(serverId, approval.profile, approval.challenge)
      setIssued(result)
      setApproval(null)
      setChallenge("")
      setPicked("")
    } catch (failure) {
      setApproval(null)
      setError(failure)
      void options.refetch()
    } finally {
      setPending(false)
    }
  }

  return <section className={`min-w-0 space-y-3 p-4 ${card}`} aria-labelledby={id} aria-busy={pending}>
    <h2 id={id} className="text-sm font-semibold text-ink">{t("federation.recovery")}</h2>
    {!options.data && <p role={options.error ? "alert" : "status"} className={options.error ? "text-sm text-alarm" : "text-sm text-muted"}>
      {t(options.error ? complaint(options.error) : "apiTokens.loading")}
    </p>}
    {options.data && stored.length === 0 && <p role="status" className="text-sm text-muted">{t("federation.recoveryNoCopies")}</p>}
    {stored.length > 0 && <form className="space-y-3" onSubmit={(event) => {
      event.preventDefault()
      if (ready && !pending) {
        setError(null)
        setApproval({ profile: selected, challenge: challenge.trim() })
      }
    }}>
      <fieldset className="min-w-0 space-y-3" disabled={pending}>
        <CopyField title={t("federation.recoveryDevicePage")} value={recoveryPage.href} />
        {stored.length > 8 && <input type="search" aria-label={t("action.search")} placeholder={t("action.search")}
          value={filter} onChange={(event) => setFilter(event.target.value)} className={field} />}
        <div className="space-y-1">
          <label htmlFor={id + "-profile"} className={label}>{t("federation.recoveryProfile")}</label>
          <select id={id + "-profile"} className={`w-full min-w-0 ${field}`} value={selected ? picked : ""}
            onChange={(event) => setPicked(event.target.value)} required>
            <option value="">{t("federation.recoveryChoose")}</option>
            {choices.map((item) => <option key={optionKey(item)} value={optionKey(item)}>{profileLabel(item)}</option>)}
          </select>
        </div>
        <div className="space-y-1">
          <label htmlFor={id + "-challenge"} className={label}>{t("federation.recoveryChallenge")}</label>
          <input id={id + "-challenge"} className={`w-full font-mono ${field}`} value={challenge}
            onChange={(event) => setChallenge(event.target.value)} maxLength={64} autoComplete="off" spellCheck={false} required />
        </div>
        <div className="flex justify-end">
          <button type="submit" className={primary} disabled={!ready}>{t("federation.recoveryIssue")}</button>
        </div>
      </fieldset>
    </form>}
    {error !== null && <p role="alert" className="text-sm text-alarm">{t(complaint(error))}</p>}
    {approval !== null && <Dialog title={t("federation.recoveryConfirm")} onClose={() => {
      if (!pending) { setApproval(null) }
    }} actions={<>
      <button type="button" className={secondary} disabled={pending} onClick={() => setApproval(null)}>{t("apiTokens.cancel")}</button>
      <button type="button" className={`flex items-center gap-2 ${primary}`} disabled={pending} onClick={() => void issue()}>
        {pending && <Glyph name="refresh" className="size-4 motion-safe:animate-spin" />}
        {t(pending ? "federation.recoveryIssuing" : "federation.recoveryIssue")}
      </button>
    </>}>
      <p className="break-all font-medium">{profileLabel(approval.profile)}</p>
      <p className="mt-2">{t("federation.recoveryVerify")}</p>
    </Dialog>}
    {issued !== null && <Dialog title={t("federation.recoveryCode")} onClose={() => setIssued(null)} actions={
      <button type="button" className={primary} onClick={() => setIssued(null)}>{t("apiTokens.done")}</button>
    }>
      <div className="space-y-3">
        <CopyField title={t("federation.recoveryDevicePage")} value={address} />
        <CopyField title={t("federation.recoveryCode")} value={issued.code} />
        <p>{t("federation.expires", { at: new Date(issued.expiresAt).toLocaleString(language) })}</p>
      </div>
    </Dialog>}
  </section>
}

function optionKey(item: FederationRecoveryOption) {
  return `${item.role}:${item.replicaId}:${item.memberId}:${item.revision}`
}

function CopyField({ title, value }: { title: string; value: string }) {
  const t = useText()
  const id = useId()
  const input = useRef<HTMLInputElement>(null)
  const [copied, setCopied] = useState(false)

  async function copy() {
    try {
      await navigator.clipboard.writeText(value)
      setCopied(true)
    } catch {
      input.current?.focus()
      input.current?.select()
    }
  }

  return <div className="space-y-1">
    <label htmlFor={id} className={label}>{title}</label>
    <div className="flex min-w-0 flex-wrap items-center gap-2">
      <input id={id} ref={input} className={`min-w-0 flex-1 font-mono ${field}`} value={value}
        autoComplete="off" readOnly spellCheck={false} />
      <button type="button" className={tool} onClick={() => void copy()} aria-live="polite">
        {t(copied ? "apiTokens.copied" : "apiTokens.copy")}
      </button>
    </div>
  </div>
}
