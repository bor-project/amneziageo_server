import { FormFooter } from "@/components/FormFooter"
import { RequestProblem } from "@/components/RequestProblem"
import { useRef, useState } from "react"
import type { FormEvent } from "react"
import { Link } from "react-router-dom"
import { createInvitation, useFederationRoles } from "@/api/federation"
import { useConfigs } from "@/api/configs"
import { proxyTargetAddress } from "@/components/proxyTargetView"
import type { RoleDirection } from "@/api/federation"
import { useTail } from "@/components/crumbs"
import { FederationRoleFields, LocalServerAddress } from "@/components/FederationRoleFields"
import { card, field, label, primary, secondary } from "@/components/styles"
import { useLanguage, useText } from "@/i18n"
import { useServerEntry } from "@/components/useServerEntry"

export function FederationInvite() {
  const t = useText()
  const language = useLanguage()
  const { back, role } = useServerEntry()
  const available = useFederationRoles()
  const [address, setAddress] = useState(document.baseURI)
  const [choice, setRoles] = useState<RoleDirection[] | null>(null)
  const [udp, setUdp] = useState(false)
  const [interfaces, setInterfaces] = useState<number[]>([])
  const configs = useConfigs(udp)
  const choices = (configs.data ?? []).filter((item) =>
    item.isEnabled && !item.udpPrivate && item.host.trim() !== "" && item.listenPort > 0 && item.listenPort <= 65535)
  const selected = choices.filter((item) => interfaces.includes(item.id)).map((item) => item.id)
  const offered: RoleDirection[] = (available.data ?? []).map((item) => ({ role: item, direction: "both" }))
  const roles = (choice ?? offered.filter((item) => item.role === role))
    .filter((item) => available.data?.includes(item.role))
  const [created, setCreated] = useState<Awaited<ReturnType<typeof createInvitation>> | null>(null)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const [copied, setCopied] = useState(false)
  const text = useRef<HTMLTextAreaElement>(null)
  const ready = udp ? configs.isSuccess && selected.length > 0 : available.isSuccess && roles.length > 0
  useTail([{ label: t("federation.createInvitation") }])

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (pending || !ready) { return }
    setPending(true)
    setError(null)
    try {
      setCreated(await createInvitation(address.trim(), udp ? [] : roles, udp ? selected : undefined))
    } catch (failure) {
      setError(failure)
    } finally {
      setPending(false)
    }
  }

  async function copy() {
    if (created === null) { return }
    try {
      await navigator.clipboard.writeText(created.invitation)
      setCopied(true)
    } catch {
      text.current?.focus()
      text.current?.select()
    }
  }

  if (created !== null) {
    return <div className="mt-4 flex min-w-0 flex-col gap-4">
      <div className={`space-y-3 p-4 ${card}`}>
        <label htmlFor="federation-created" className={label}>{t("federation.invitation")}</label>
        <textarea id="federation-created" ref={text} value={created.invitation} readOnly rows={4} spellCheck={false}
          className={`font-mono ${field}`} />
        <div className="flex flex-wrap gap-x-4 gap-y-1 text-xs text-muted">
          <span>{t("federation.invitationOnce")}</span>
          <span>{t("federation.expires", { at: new Date(created.expiresAt).toLocaleString(language) })}</span>
        </div>
      </div>
      <FormFooter>
        <button type="button" className={secondary} onClick={() => void copy()} aria-live="polite">
          {t(copied ? "apiTokens.copied" : "apiTokens.copy")}
        </button>
        <Link to={back} className={primary}>{t("apiTokens.done")}</Link>
      </FormFooter>
    </div>
  }

  return <form className="mt-4 flex min-w-0 flex-col gap-4" onSubmit={(event) => void submit(event)} aria-busy={pending}>
    <div className={`space-y-4 p-4 ${card}`}>
      <LocalServerAddress value={address} onChange={setAddress} disabled={pending} />
      <label className="flex items-center gap-2 text-sm text-ink">
        <input type="checkbox" className="size-4 shrink-0 accent-brand" checked={udp} disabled={pending}
          onChange={(event) => { setUdp(event.target.checked); setError(null) }} />
        {t("federation.udpOnly")}
      </label>
      {udp ? <fieldset disabled={pending}>
        <legend className="text-sm font-semibold text-ink">{t("federation.udpInterfaces")}</legend>
        {configs.isPending && <div role="status" className="mt-2 text-sm text-muted">{t("apiTokens.loading")}</div>}
        {configs.error && <div role="alert" className="mt-2 text-sm text-alarm"><RequestProblem error={configs.error} /></div>}
        {configs.isSuccess && choices.length === 0 && <div role="status" className="mt-2 text-sm text-muted">{t("federation.udpInterfacesEmpty")}</div>}
        {choices.length > 0 && <div className="mt-2 divide-y divide-line">
          {choices.map((item) => <label key={item.id} className="flex items-start gap-2 py-2 text-sm text-ink">
            <input type="checkbox" className="mt-0.5 size-4 shrink-0 accent-brand" checked={interfaces.includes(item.id)}
              onChange={(event) => setInterfaces(event.target.checked
                ? [...interfaces, item.id]
                : interfaces.filter((id) => id !== item.id))} />
            <span className="min-w-0">
              <span className="block break-words font-medium">{item.name}</span>
              <span className="block break-all text-muted">{proxyTargetAddress({ host: item.host, port: item.listenPort })}</span>
            </span>
          </label>)}
        </div>}
      </fieldset> : <>
        {available.isPending && <div role="status" className="text-sm text-muted">{t("apiTokens.loading")}</div>}
        {available.error && <div role="alert" className="text-sm text-alarm"><RequestProblem error={available.error} /></div>}
        {available.data && <FederationRoleFields disabled={pending}
          offered={offered}
          roles={roles} onChange={setRoles} />}
      </>}
    </div>
    <FormFooter error={error}>
      <Link to={back} className={secondary}>{t("apiTokens.cancel")}</Link>
      <button type="submit" className={primary} disabled={pending || !ready}>
        {t(pending ? "federation.creating" : "federation.createInvitation")}
      </button>
    </FormFooter>
  </form>
}
