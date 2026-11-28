import { Link, Navigate, useNavigate, useParams } from "react-router-dom"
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
import { OutboundForm } from "@/components/OutboundForm"
import { ChannelState } from "@/components/RouteStates"
import { connectionCaption, connectionsOf, connectionEdit } from "@/components/outboundConnections"
import { Part } from "@/components/fields"
import { HeadActions } from "@/components/Section"
import { secondary } from "@/components/styles"
import { useTail } from "@/components/crumbs"
import { useLanguage, useText } from "@/i18n"
import { useRelatedReturn } from "@/components/routingReturn"
import { useSpot } from "@/store/spots"

export function OutboundPage({ addingConnection = false }: { addingConnection?: boolean }) {
  const { outboundId } = useParams()
  if (addingConnection) {
    return <NewOutbound parentId={Number(outboundId)} />
  }

  return outboundId === undefined ? <NewOutbound /> : <HeldOutbound outboundId={Number(outboundId)} />
}

function NewOutbound({ parentId }: { parentId?: number }) {
  const t = useText()
  const back = useSpot("/routing/channels")
  const navigate = useNavigate()
  const close = useRelatedReturn(back)
  const outbounds = useOutbounds()
  const parent = outbounds.data?.find((one) => one.id === parentId && one.parentId == null && one.kind !== "local")
  const fresh = useFreshOutbound(outbounds.data !== undefined && (parentId === undefined || parent !== undefined), nextName(outbounds.data), "wg")
  const parentLink = parent === undefined ? undefined : connectionEdit(parent.id)
  const add = useAddOutbound()

  useTail(parent === undefined ? [{ label: t("outbounds.newTitle") }]
    : [{ label: parent.name, to: parentLink }, { label: t("outbounds.newConnection") }])

  if (parentId !== undefined && parent === undefined && outbounds.data !== undefined) {
    return <Navigate to={back} replace />
  }

  if (fresh.data === undefined) {
    return <div className="mt-4 text-sm text-muted">{t("outbounds.loading")}</div>
  }

  return (
    <OutboundForm
      start={{
        ...draftOf(fresh.data),
        parentId: parent?.id ?? null,
        host: parent?.host ?? fresh.data.host,
        port: parent?.port ?? fresh.data.port,
      }}
      publicKey={fresh.data.publicKey}
      pending={add.isPending}
      error={add.error}
      onSave={(draft) => add.mutateAsync(draft)}
      onSaved={(draft) => parentLink === undefined ? close({ outbound: draft.name.trim() }) : navigate(parentLink)}
      onClose={() => parentLink === undefined ? close() : navigate(parentLink)}
    />
  )
}

function HeldOutbound({ outboundId }: { outboundId: number }) {
  const t = useText()
  const navigate = useNavigate()
  const list = useSpot("/routing/channels")
  const outbounds = useOutbounds()
  const change = useChangeOutbound()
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

  return (
    <div>
      <HeadActions>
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
      </HeadActions>

      <OutboundForm
        key={held.id}
        start={draftOf(held)}
        publicKey={held.publicKey}
        self={held.name}
        hasProxyToken={held.hasProxyToken}
        connections={held.parentId == null && held.kind !== "local"
          ? <Connections root={held} all={all} /> : undefined}
        pending={change.isPending}
        error={change.error}
        onSave={(draft) => change.mutateAsync({ id: held.id, draft })}
        onSaved={(draft) => close({ outbound: draft.name.trim() })}
        onClose={() => close()}
        onRemove={() => navigate(`/routing/channels/${held.id}/delete`)}
      />
    </div>
  )
}

function Connections({ root, all }: { root: Outbound; all: Outbound[] }) {
  const t = useText()
  const language = useLanguage()
  return <Part title={t("outbounds.connections")}>
    <div className="flex flex-col gap-2 sm:col-span-2">
      {connectionsOf(root, all).map((one) => <div key={one.id} className="flex flex-wrap items-center justify-between gap-2 text-sm">
        {one.id === root.id ? <span>{connectionCaption(t, one)}</span>
          : <Link className="text-brand-ink" to={connectionEdit(one.id)}>{connectionCaption(t, one)}</Link>}
        <ChannelState outbound={one} t={t} language={language} />
      </div>)}
      <Link className={"self-end " + secondary} to={"/routing/channels/" + root.id + "/connections/new"}>
        {t("outbounds.newConnection")}
      </Link>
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
