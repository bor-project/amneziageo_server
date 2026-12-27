import { OutboundRemove } from "@/pages/OutboundRemove"
import { Link, Navigate, useLocation, useNavigate, useParams, useSearchParams } from "react-router-dom"
import {
  draftOf,
  useAddOutbound,
  useApplyOutbound,
  useChangeOutbound,
  useFreshOutbound,
  useOutbounds,
  useProbeOutbound,
} from "@/api/outbounds"
import type { Outbound } from "@/api/outbounds"
import { AdminDetails } from "@/components/AdminDetails"
import { RequestProblem } from "@/components/RequestProblem"
import { OutboundForm } from "@/components/OutboundForm"
import { XrayOutboundForm } from "@/components/XrayOutboundForm"
import { ChannelState } from "@/components/RouteStates"
import { connectionCaption, connectionsOf, connectionEdit, proxyLabel } from "@/components/outboundConnections"
import { Part } from "@/components/fields"
import { Glyph } from "@/components/Glyph"
import { HeadActions } from "@/components/Section"
import { secondary, tool } from "@/components/styles"
import { useTail } from "@/components/crumbs"
import { useEditorRevision } from "@/components/EditorExit"
import { useLanguage, useText } from "@/i18n"
import { useRelatedReturn } from "@/components/routingReturn"
import { useSpot } from "@/store/spots"

export function OutboundPage({ addingConnection = false }: { addingConnection?: boolean }) {
  const { outboundId } = useParams()
  const [query] = useSearchParams()
  if (addingConnection) {
    return <NewOutbound parentId={Number(outboundId)} />
  }

  if (outboundId === undefined && query.get("transport") === "xray") {
    return <XrayOutboundForm peer={query.get("peer")} />
  }

  return outboundId === undefined ? <NewOutbound /> : <HeldOutbound outboundId={Number(outboundId)} />
}

function NewOutbound({ parentId }: { parentId?: number }) {
  const t = useText()
  const back = useSpot("/routing/channels")
  const navigate = useNavigate()
  const close = useRelatedReturn(back)
  const { state } = useLocation()
  const [revision, restart] = useEditorRevision()
  const outbounds = useOutbounds()
  const parent = outbounds.data?.find((one) => one.id === parentId && one.parentId == null && one.kind !== "local")
  const fresh = useFreshOutbound(outbounds.data !== undefined && (parentId === undefined || parent !== undefined), nextName(outbounds.data), "wg")
  const parentLink = parent === undefined ? undefined : connectionEdit(parent.id)
  const add = useAddOutbound()
  const probe = useProbeOutbound()

  useTail(parent === undefined ? [{ label: t("outbounds.newTitle") }]
    : [{ label: parent.name, to: parentLink }, { label: t("outbounds.newConnection") }])

  if (parentId !== undefined && parent === undefined && outbounds.data !== undefined) {
    return <Navigate to={back} replace />
  }

  if (fresh.data === undefined) {
    return <div className="mt-4 text-sm text-muted">{t("outbounds.loading")}</div>
  }

  async function save(draft: Parameters<typeof add.mutateAsync>[0]) {
    const saved = (await add.mutateAsync(draft)).data
    void probe.mutateAsync(saved.id).catch(() => undefined)
    return saved
  }

  return (
    <OutboundForm
      key={revision}
      start={{
        ...draftOf(fresh.data),
        parentId: parent?.id ?? null,
        host: parent?.host ?? fresh.data.host,
        port: parent?.port ?? fresh.data.port,
      }}
      publicKey={fresh.data.publicKey}
      pending={add.isPending}
      error={add.error}
      onSave={(draft, leave) => void save(draft).then((saved) => leave(() => navigate(connectionEdit(saved.id), { replace: true, state }))).catch(() => undefined)}
      onApply={async (draft, leave) => {
        const saved = await save(draft)
        leave(() => navigate(connectionEdit(saved.id), { replace: true, state }))
        return saved
      }}
      onCancel={() => { add.reset(); restart() }}
      onClose={() => parentLink === undefined ? close() : navigate(parentLink)}
    />
  )
}

function HeldOutbound({ outboundId }: { outboundId: number }) {
  const t = useText()
  const list = useSpot("/routing/channels")
  const outbounds = useOutbounds()
  const change = useChangeOutbound()
  const [revision, restart] = useEditorRevision()
  const apply = useApplyOutbound()
  const probe = useProbeOutbound()
  const all = outbounds.data ?? []
  const held = all.find((one) => one.id === outboundId)
  const parent = all.find((one) => one.id === held?.parentId)
  const back = parent === undefined ? list : connectionEdit(parent.id)
  const close = useRelatedReturn(back)

  useTail(held === undefined ? [] : parent === undefined ? [{ label: held.name }]
    : [{ label: parent.name, to: back }, { label: held.name }])

  if (held === undefined) {
    return outbounds.data === undefined ? (
      <div className="mt-4 text-sm text-muted">{t("outbounds.loading")}</div>
    ) : (
      <Navigate to={back} replace />
    )
  }

  if (held.kind === "xray") {
    return <XrayOutboundForm key={held.id} held={held} peer={held.xrayPeer ?? null} />
  }

  return (
    <div>
      {held.kind === "local" && <HeadActions>
        <button
          type="button"
          onClick={() => void probe.mutateAsync(held.id).catch(() => undefined)}
          disabled={probe.isPending}
          className={`flex h-10 items-center ${secondary}`}
        >
          {t("outbounds.probeNow")}
        </button>
        <button
          type="button"
          onClick={() => void apply.mutateAsync(held.id).catch(() => undefined)}
          disabled={apply.isPending}
          className={`flex h-10 items-center ${secondary}`}
        >
          {t("outbounds.apply")}
        </button>
      </HeadActions>}

      {probe.isError && <div role="alert" className="text-sm text-alarm"><RequestProblem error={probe.error} /></div>}
      {apply.isError && <div role="alert" className="text-sm text-alarm"><RequestProblem error={apply.error} /></div>}
      <OutboundForm
        key={`${held.id}:${revision}`}
        start={draftOf(held)}
        publicKey={held.publicKey}
        self={held.name}
        hasProxyToken={held.hasProxyToken}
        connections={held.kind !== "local"
          ? <Connections root={held} all={all} checking={probe.isPending} onCheck={() => void probe.mutateAsync(held.id).catch(() => undefined)} />
          : undefined}
        pending={change.isPending}
        error={change.error}
        onSave={(draft) => void change.mutateAsync({ id: held.id, draft }).then(restart).catch(() => undefined)}
        onApply={async (draft) => {
          const saved = (await change.mutateAsync({ id: held.id, draft })).data
          void probe.mutateAsync(saved.id).catch(() => undefined)
          restart()
          return saved
        }}
        onCancel={() => { change.reset(); restart() }}
        onClose={() => close({ outbound: held.name })}
        removal={(controls) => <OutboundRemove {...controls} held={held} back={back} />}
      />
    </div>
  )
}

function Connections({ root, all, checking, onCheck }: { root: Outbound; all: Outbound[]; checking: boolean; onCheck: () => void }) {
  const t = useText()
  const language = useLanguage()
  return <Part title={
    <div className="flex items-center justify-between gap-2">
      <span>{t("outbounds.connections")}</span>
      <button type="button" className={`shrink-0 font-normal ${tool}`} disabled={checking} onClick={onCheck}>
        <Glyph name="refresh" className={`size-4 ${checking ? "motion-safe:animate-spin" : ""}`} />
        {t("outbounds.probeNow")}
      </button>
    </div>
  }>
    <div className="flex flex-col gap-2 sm:col-span-2">
      {connectionsOf(root, all).map((one) => <div key={one.id} className="flex flex-wrap items-center justify-between gap-2 text-sm">
        {one.id === root.id ? <span>{t("outbounds.mainConnection")} · {root.kind === "ws" && root.discovery?.active == null ? "WebSocket" : "AmneziaWG"}</span>
          : <Link className="text-brand-ink" to={connectionEdit(one.id)}>{connectionCaption(t, one)}</Link>}
        {one.id === root.id && one.discovery?.active ? <span className="text-muted">{t("outbounds.inactiveConnection")}</span>
          : <ChannelState outbound={one} t={t} language={language} />}
      </div>)}
      {root.discovery?.offers.map((one) => <div key={one.id} className="flex flex-wrap items-center justify-between gap-2 text-sm">
        <span className="min-w-0 [overflow-wrap:anywhere]">{proxyLabel(one)}</span>
        {root.discovery?.active === one.id ? <ChannelState outbound={root} t={t} language={language} />
          : <span className={one.reached ? "text-good" : "text-muted"}>
            {t(!one.compatible ? "outbounds.unsupportedProxy" : one.reached === null ? "outbounds.notChecked" : one.reached ? "outbounds.reached" : "outbounds.unreachable")}
          </span>}
      </div>)}
      {root.isEnabled && (root.discovery?.fault || root.state?.fault) && (
        <div role="alert" className="text-sm text-warn">
          {root.state?.fault && <div>{t("outbounds.checkConnection")}</div>}
          {root.discovery?.fault && <div>{t("outbounds.helloUnavailable")}</div>}
          <AdminDetails text={t("outbounds.adminCheck", { id: root.id })} />
        </div>
      )}
    </div>
  </Part>
}

function nextName(outbounds: Outbound[] | undefined): string {
  const taken = new Set((outbounds ?? []).map((one) => one.name))
  let at = 1
  while (taken.has(`out${at}`)) {
    at++
  }

  return `out${at}`
}
