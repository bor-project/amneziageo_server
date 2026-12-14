import { useRemoveOutbound } from "@/api/outbounds"
import type { Outbound } from "@/api/outbounds"
import { WayHolders } from "@/components/Holders"
import { ConfirmRemoval } from "@/components/FormFooter"
import type { RemovalControls } from "@/components/FormFooter"
import { useText } from "@/i18n"

export function OutboundRemove({ held, back, cancel, removed }: RemovalControls & { held: Outbound; back: string }) {
  const t = useText()
  const remove = useRemoveOutbound()

  return <ConfirmRemoval title={t("outbounds.removeTitle", { name: held.name })} mutation={remove} onCancel={cancel}
    target={held.id} onSuccess={() => removed(back)}>
    <div>
      {held.kind === "local" ? t("outbounds.kindLocal") : `${held.host}:${held.port}`}
    </div>
    <WayHolders name={held.name} />
  </ConfirmRemoval>
}
