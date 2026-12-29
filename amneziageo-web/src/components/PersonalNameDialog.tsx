import { useId, useState } from "react"
import { complaintCode } from "@/api/auth"
import { useSaveName } from "@/api/personal"
import type { NamingTarget } from "@/api/personal"
import { Dialog } from "@/components/Dialog"
import { RequestProblem } from "@/components/RequestProblem"
import { field, label, primary, secondary } from "@/components/styles"
import { useText } from "@/i18n"

export function PersonalNameDialog({ target, stale, close }: {
  target: NamingTarget; stale: boolean; close: () => void
}) {
  const t = useText()
  const form = useId()
  const save = useSaveName()
  const creating = target.kind === "new"
  const previous = creating ? "" : target.name
  const [value, setValue] = useState(previous)
  const name = value.trim()
  const changed = (stale && !save.isPending && !save.isSuccess) || complaintCode(save.error) === "personal-changed"
  const max = target.kind === "xray" ? 64 : 128
  const valid = !changed && !!name && name !== previous && name.length <= max
  const cancel = () => { if (!save.isPending) close() }
  const title = creating ? "personal.addDevice" : target.kind === "device" ? "personal.renameDevice" : "personal.renameProfile"

  return <Dialog title={t(title)} onClose={cancel} actions={
    <div className="grid w-full auto-rows-fr gap-2 min-[450px]:grid-cols-2">
      <button type="button" className={secondary} disabled={save.isPending} onClick={cancel}>{t("action.cancel")}</button>
      <button type="submit" form={form} className={primary} disabled={save.isPending || !valid}>
        {t(save.isPending ? "clients.busy" : creating ? "personal.change.create" : "clients.save")}
      </button>
    </div>
  }>
    <form id={form} className="space-y-3" onSubmit={(event) => {
      event.preventDefault()
      if (valid && !save.isPending) save.mutate({ target, name }, { onSuccess: close })
    }}>
      <label className={label}>
        {t("clients.name")}
        <input required className={`mt-1 ${field}`} maxLength={max} value={value}
          disabled={save.isPending || changed} onChange={(event) => {
            save.reset()
            setValue(event.target.value)
          }} />
      </label>
      {(changed || save.error) && <div role="alert" className="text-alarm">
        {changed ? t("personal.changed") : <RequestProblem error={save.error} />}
      </div>}
    </form>
  </Dialog>
}
