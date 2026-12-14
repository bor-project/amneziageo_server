import { FieldError, ValidationMessage } from "@/components/FormValidation"
import { FormFooter } from "@/components/FormFooter"
import { useRef, useState } from "react"
import type { ReactNode } from "react"
import { EditorClose, useEditorExit } from "@/components/EditorExit"
import type { EditorNavigation } from "@/components/EditorExit"
import { tunnelFault } from "@/api/tunnelAddressConflict"
import type { Obfuscation } from "@/api/configs"
import { draftOf, useImportOutbound, useOutboundKeys, useOutboundProxies, useOutbounds } from "@/api/outbounds"
import { useConfigs, useQuicProfile } from "@/api/configs"
import { useBalancers } from "@/api/balancers"
import { interfaceNameFault, interfaceNameValue } from "@/components/interfaceNames"
import type { Outbound, OutboundDraft } from "@/api/outbounds"
import { WayUse } from "@/components/Holders"
import { ObfuscationFields } from "@/components/Obfuscation"
import { headerProtectionMtu } from "@/components/headerProtection"
import { Count, Flag, Line, ListLine, Part, Pick, Switch } from "@/components/fields"
import { danger, field, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { same } from "@/store/draftSlice"

export function OutboundForm({
  start,
  publicKey,
  self,
  pending,
  error,
  onSave,
  onApply,
  onCancel,
  onClose,
  onRemove,
  connections,
  hasProxyToken = false,
}: {
  start: OutboundDraft
  publicKey: string
  self?: string
  pending: boolean
  error: unknown
  onSave: (draft: OutboundDraft, leave: EditorNavigation) => void
  onApply: (draft: OutboundDraft, leave: EditorNavigation) => Promise<Outbound>
  onCancel: () => void
  onClose: () => void
  onRemove?: () => void
  connections?: ReactNode
  hasProxyToken?: boolean
}) {
  const t = useText()
  const keys = useOutboundKeys()
  const read = useImportOutbound()
  const nameCustomized = useRef(self !== undefined)
  const nameChanges = useRef(0)
  const outbounds = useOutbounds().data ?? []
  const configs = useConfigs().data ?? []
  const balancers = useBalancers().data ?? []
  const [draft, setDraft] = useState(start)
  const [obfuscationRevision, setObfuscationRevision] = useState(0)
  const profile = useQuicProfile("outbounds")
  const [catalog, setCatalog] = useState(start.proxyId != null)
  const proxies = useOutboundProxies(draft.host, draft.port, catalog && draft.kind === "ws")
  const proxy = proxies.data?.find((one) => one.id === draft.proxyId)
  const tokenKept = hasProxyToken && draft.proxyId === start.proxyId && draft.proxyToken === undefined
  const proxyMissing = draft.kind === "ws" && catalog &&
    (proxy === undefined || !proxy.allowAnonymous && !tokenKept && !draft.proxyToken?.trim())
  const [shown, setShown] = useState(publicKey)
  const [text, setText] = useState("")
  const [readingFile, setReadingFile] = useState(false)
  const [fileFailed, setFileFailed] = useState(false)
  const fileInput = useRef<HTMLInputElement>(null)
  const reading = readingFile || read.isPending || profile.isPending
  const edited = !same(draft, start)
  const { leave, prompt } = useEditorExit(edited || text.length > 0, pending || reading)
  const name = interfaceNameFault(t, draft.name, [...outbounds.filter((one) => one.name !== self).map((one) => one.name), ...balancers.map((one) => one.name), ...(self !== undefined && interfaceNameValue(draft.name) === start.name ? [] : configs.map((one) => one.name))])

  function put(change: Partial<OutboundDraft>) {
    setDraft({ ...draft, ...change })
  }

  function twist(change: Partial<Obfuscation>, generated = false) {
    setDraft((current) => ({
      ...current,
      mtu: generated ? headerProtectionMtu(current.mtu, current.obfuscation.headerProtectionKey) : current.mtu,
      obfuscation: { ...current.obfuscation, ...change },
    }))
  }

  async function pair() {
    const made = await keys.mutateAsync()
    setDraft({ ...draft, privateKey: made.privateKey })
    setShown(made.publicKey)
  }

  async function take(config: string, apply = false) {
    const revision = nameChanges.current
    const found = await read.mutateAsync({ name: nameCustomized.current ? draft.name : "", config }).catch(() => null)
    if (found === null) {
      return
    }
    const imported = {
      ...draft,
      name: nameChanges.current === revision ? found.name : draft.name,
      kind: draft.kind === "ws" ? draft.kind : found.kind,
      host: found.host,
      port: found.port,
      service: found.service,
      privateKey: found.privateKey ?? "",
      peerKey: found.peerKey,
      presharedKey: found.presharedKey ?? "",
      address: found.address,
      dns: found.dns ?? [],
      mtu: found.mtu,
      keepalive: found.keepalive,
      obfuscation: found.obfuscation,
    }
    if (apply) {
      const saved = await onApply(imported, leave).catch(() => null)
      if (saved === null) { return }
      setDraft(draftOf(saved))
      setShown(saved.publicKey)
    } else {
      setDraft(imported)
      setShown(found.publicKey)
    }
    profile.reset()
    setObfuscationRevision((value) => value + 1)
    setText("")
  }

  async function takeFile(file: File | undefined) {
    if (file === undefined) {
      return
    }

    setReadingFile(true)
    setFileFailed(false)
    read.reset()
    try {
      const config = await file.text()
      setText(config)
      await take(config)
    } catch {
      setFileFailed(true)
    } finally {
      setReadingFile(false)
    }
  }

  const tunnel = draft.kind === "wg" || draft.kind === "ws"

  return (
    <div className="mt-4 flex flex-col gap-4">
      <EditorClose onClose={onClose} pending={pending || reading} />
      {tunnel && (
        <Part title={t("outbounds.import")}>
          <div className="sm:col-span-2">
            <label className={label} htmlFor="outbound-config">{t("outbounds.paste")}</label>
            <textarea
              id="outbound-config"
              value={text}
              rows={5}
              autoComplete="off"
              spellCheck={false}
              onChange={(event) => {
                setText(event.target.value)
                setFileFailed(false)
                read.reset()
              }}
              disabled={pending || reading}
              className={`mt-1 font-mono text-xs ${field}`}
            />
          </div>
          <div className="sm:col-span-2 flex flex-wrap justify-end gap-2">
            <input
              ref={fileInput}
              type="file"
              accept=".conf,.ini,.txt,text/plain"
              hidden
              onChange={(event) => {
                const file = event.currentTarget.files?.[0]
                event.currentTarget.value = ""
                void takeFile(file)
              }}
            />
            <button type="button" onClick={() => fileInput.current?.click()} disabled={pending || reading} className={secondary}>
              {t("outbounds.configFile")}
            </button>
            <button type="button" onClick={() => void take(text)} disabled={pending || reading || text.trim().length === 0} className={secondary}>
              {t("outbounds.read")}
            </button>
            <button type="button" onClick={() => void take(text, true)} disabled={pending || reading || text.trim().length === 0} className={primary}>
              {t("outbounds.apply")}
            </button>
          </div>
          {fileFailed && <div className="text-sm text-alarm sm:col-span-2" role="alert"><ValidationMessage>{t("outbounds.configFileError")}</ValidationMessage></div>}
          {read.error != null && <div className="text-sm text-alarm sm:col-span-2" role="alert"><ValidationMessage>{tunnelFault(t, read.error)}</ValidationMessage></div>}
        </Part>
      )}
      <Part title={t("outbounds.settings")}>
        <div className="sm:col-span-2">
          <Switch
            id="outbound-enabled"
            caption={t("outbounds.enabled")}
            value={draft.isEnabled}
            onChange={(value) => put({ isEnabled: value })}
          />
        </div>
        <Line
          id="outbound-name"
          caption={t("outbounds.name")}
          value={draft.name}
          wide
          onChange={(value) => {
            nameCustomized.current = true
            nameChanges.current++
            put({ name: value })
          }}
          fault={name}
        />
      </Part>

      {connections}

      {self !== undefined && (
        <WayUse
          name={self}
          ruleLinks={draft.ruleLinks}
          onRuleLinks={(ruleLinks) => put({ ruleLinks })}
          balancers={draft.balancers}
          onBalancers={(balancers) => put({ balancers })}
        />
      )}

      <Part title={t("outbounds.probe")}>
        <Line
          id="outbound-probe"
          caption={t("outbounds.probeServer")}
          value={draft.probe}
          onChange={(value) => put({ probe: value })}
        />
        <Count
          id="outbound-probe-every"
          caption={t("outbounds.probeEvery")}
          value={draft.probeEvery}
          onChange={(value) => put({ probeEvery: value })}
        />
      </Part>

      {tunnel && (
        <Part title={t("outbounds.server")}>
          <Line
            id="outbound-host"
            caption={t("outbounds.host")}
            value={draft.host}
            onChange={(value) => put({ host: value })}
          />
          <Count
            id="outbound-port"
            caption={t("outbounds.port")}
            value={draft.port}
            onChange={(value) => put({ port: value })}
          />
          {draft.kind === "ws" && <>
            <Pick id="outbound-proxy-source" caption={t("outbounds.proxySource")} value={catalog ? "catalog" : "url"}
              onChange={(value) => {
                setCatalog(value === "catalog")
                put({ proxyId: value === "catalog" ? start.proxyId : null, proxyToken: undefined })
              }}>
              <option value="url">{t("outbounds.proxyUrl")}</option>
              <option value="catalog">{t("outbounds.proxyCatalog")}</option>
            </Pick>
            {catalog ? <>
              <Pick id="outbound-proxy-id" caption={t("outbounds.proxyCatalog")} value={String(draft.proxyId ?? "")}
                onChange={(value) => put({ proxyId: value === "" ? null : Number(value), proxyToken: undefined })}>
                <option value="">{t("rules.pick")}</option>
                {draft.proxyId != null && proxy === undefined && <option value={draft.proxyId} disabled>#{draft.proxyId}</option>}
                {(proxies.data ?? []).map((one) => <option key={one.id} value={one.id}>{one.name} · {one.host}:{one.port}</option>)}
              </Pick>
              {proxyMissing && !proxies.isPending && proxy === undefined && <FieldError>{t("validation.proxy")}</FieldError>}
              {draft.proxyId != null && <div className="sm:col-span-2">
                <label className={label} htmlFor="outbound-proxy-token">{t("outbounds.proxyToken")}</label>
                <input id="outbound-proxy-token" type="password" autoComplete="new-password"
                  value={draft.proxyToken ?? ""} placeholder={tokenKept ? t("outbounds.proxyTokenKept") : undefined}
                  onChange={(event) => put({ proxyToken: event.target.value })} className={field} />
                {proxyMissing && proxy && <FieldError>{t("validation.proxyToken")}</FieldError>}
              </div>}
            </> : <Line id="outbound-proxy" caption={t("outbounds.proxyUrl")} value={draft.proxy}
              onChange={(value) => put({ proxy: value })} />}
          </>}
          <ListLine
            id="outbound-address"
            caption={t("outbounds.address")}
            value={draft.address}
            onChange={(address) => put({ address })}
            wide
          />
          <Count
            id="outbound-mtu"
            caption={t("outbounds.mtu")}
            value={draft.mtu}
            onChange={(value) => put({ mtu: value })}
          />
          <Count
            id="outbound-keepalive"
            caption={t("outbounds.keepalive")}
            value={draft.keepalive}
            onChange={(value) => put({ keepalive: value })}
          />
          <Flag
            id="outbound-close-private"
            caption={t("outbounds.closePrivate")}
            value={draft.closePrivate}
            onChange={(value) => put({ closePrivate: value })}
          />
        </Part>
      )}

      <Part title={t("tab.dns")}>
        <div className="sm:col-span-2"><ListLine id="outbound-dns" caption={t("routing.serverDns")} value={draft.dns} onChange={(dns) => put({ dns })} /></div>
      </Part>

      {tunnel && (
        <Part title={t("outbounds.keys")}>
          <Line
            id="outbound-private"
            caption={t("outbounds.private")}
            value={draft.privateKey}
            onChange={(value) => put({ privateKey: value.trim() })}
            wide
          />
          <div className="sm:col-span-2 flex items-end gap-3">
            <div className="min-w-0 flex-1">
              <span className={label}>{t("outbounds.public")}</span>
              <div className={`mt-1 truncate ${field}`}>{shown}</div>
            </div>
            <button type="button" onClick={() => void pair()} disabled={keys.isPending} className={secondary}>
              {t("outbounds.newKeys")}
            </button>
          </div>
          <Line
            id="outbound-peer"
            caption={t("outbounds.peerKey")}
            value={draft.peerKey}
            onChange={(value) => put({ peerKey: value.trim() })}
            wide
          />
          <Line
            id="outbound-preshared"
            caption={t("outbounds.preshared")}
            value={draft.presharedKey}
            onChange={(value) => put({ presharedKey: value.trim() })}
            wide
          />
        </Part>
      )}

      {tunnel && (
        <Part title={t("outbounds.obfuscation")}>
          <ObfuscationFields key={obfuscationRevision} id="outbound" cover={draft.obfuscation} onChange={twist} profile={profile} />
        </Part>
      )}

      <FormFooter message={error != null ? tunnelFault(t, error) : undefined}>
        {onRemove !== undefined && (
          <button type="button" onClick={onRemove} className={`mr-auto ${danger}`}>
            {t("outbounds.remove")}
          </button>
        )}
        <button type="button" onClick={onCancel} disabled={(!edited && text.length === 0) || pending || reading} className={secondary}>
          {t("outbounds.cancel")}
        </button>
        <button
          type="button"
          onClick={() => onSave(draft, leave)}
          disabled={draft.ruleLinks?.some((one) => !one.action) || !edited || pending || reading || name.length > 0 || proxyMissing}
          className={primary}
        >
          {pending ? t("outbounds.busy") : t("outbounds.save")}
        </button>
      </FormFooter>
      {prompt}
    </div>
  )
}
