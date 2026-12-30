import { useEffect, useId, useState } from "react"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "@/api/client"
import { Dialog } from "@/components/Dialog"
import { Switch } from "@/components/fields"
import { RequestProblem } from "@/components/RequestProblem"
import { danger, primary, secondary, tool } from "@/components/styles"
import { useText } from "@/i18n"

type Target = { kind: "template" | "awg" | "xray" | "personal"; id: string; name: string }
type Draft = { stamp: string; bindDevice: boolean | null; amneziaGeoOnly: boolean | null }
type Access = Draft & {
  templateBindDevice: boolean
  templateAmneziaGeoOnly: boolean
  bound: boolean
  remote: boolean
  pending: boolean
}

export function ProfileAccessButton({ kind, id, name }: Target) {
  const t = useText()
  const [open, setOpen] = useState(false)
  const path = "/personal/profile-access/" + kind + "/" + id
  const title = t("profileAccess.title")
  return <>
    <button type="button" className={tool} aria-label={title + " · " + name} onClick={() => setOpen(true)}>
      {title}
    </button>
    {open && <AccessDialog key={path} path={path} name={name} template={kind === "template"} close={() => setOpen(false)} />}
  </>
}

function AccessDialog({ path, name, template, close }: {
  path: string; name: string; template: boolean; close: () => void
}) {
  const t = useText()
  const cache = useQueryClient()
  const [draft, setDraft] = useState<Draft | null>(null)
  const [confirm, setConfirm] = useState(false)
  const key = ["profile-access", path]
  const read = useQuery({
    queryKey: key,
    queryFn: async ({ signal }) => (await client.get<Access>(path, { signal })).data,
    retry: false, gcTime: 0, staleTime: Infinity,
  })
  const save = useMutation({
    mutationFn: async ({ fields, unlink }: { fields: Draft; unlink: boolean }) => {
      const data = { bindDevice: fields.bindDevice, amneziaGeoOnly: fields.amneziaGeoOnly, stamp: fields.stamp }
      return (unlink ? await client.post<Access>(path + "/unbind", data) : await client.put<Access>(path, data)).data
    },
    onSuccess: (next, { unlink }) => {
      cache.setQueryData(key, next)
      setDraft(null)
      setConfirm(false)
      if (!unlink) close()
    },
    onError: () => {
      setDraft(null)
      setConfirm(false)
      void read.refetch()
    },
  })
  const current = read.data
  const watching = !template && !!current && !current.remote && !read.error && !draft && !confirm
    && !save.isPending && (current.bindDevice ?? current.templateBindDevice)
  const watch = useQuery({
    queryKey: ["profile-access-watch", path, current?.stamp, current?.pending],
    enabled: watching, gcTime: 0,
    queryFn: async ({ signal }) => {
      const params = { after: current?.stamp }
      const response = await client.get<Access>(path, { signal, params, timeout: 35000 })
      return response.data
    },
    refetchInterval: (query) => query.state.error ? 5000 : 1000,
  })
  useEffect(() => {
    const next = watch.data
    if (watching && next && (next.stamp !== current?.stamp || next.pending !== current?.pending)) {
      cache.setQueryData(["profile-access", path], next)
    }
  }, [watching, watch.data, current, cache, path])
  const fields = draft ?? current
  const disabled = save.isPending || read.isFetching || !!read.error || !!current?.remote
  const changed = current && fields && (current.bindDevice !== fields.bindDevice ||
    current.amneziaGeoOnly !== fields.amneziaGeoOnly)
  const cancel = () => { if (!save.isPending) { if (confirm) setConfirm(false); else close() } }
  const action = confirm ? t("profileAccess.unbind") : current?.pending ? t("personal.retry") : t("clients.save")
  const unlink = !template && !confirm
  return <Dialog wide title={t(confirm ? "profileAccess.confirm" : "profileAccess.title")} onClose={cancel}
    actions={<div className={`grid w-full auto-rows-fr gap-2 ${unlink ? "min-[590px]:grid-cols-3" : "min-[450px]:grid-cols-2"}`}>
      {unlink && <button type="button" className={danger} disabled={disabled || !current?.bound || !!changed}
        onClick={() => setConfirm(true)}>{t("profileAccess.unbind")}</button>}
      <button type="button" className={secondary} disabled={save.isPending} onClick={cancel}>{t("configs.cancel")}</button>
      <button type="button" className={confirm ? danger : primary}
        disabled={disabled || !fields || (!confirm && !changed && !current?.pending)}
        onClick={() => fields && save.mutate({ fields, unlink: confirm })}>{action}</button>
    </div>}>
    <h3 className="mb-2 wrap-anywhere font-semibold">{name}</h3>
    {read.isPending && <div role="status">{t("clients.loading")}</div>}
    {read.error && <RequestProblem error={read.error} />}
    {current?.remote && <div role="alert">{t("profileAccess.remote")}</div>}
    {!confirm && current && fields && !current.remote &&
      <AccessFields current={current} template={template} fields={fields} disabled={disabled} change={setDraft} />}
    {save.error && <RequestProblem error={save.error} />}
  </Dialog>
}

export function AccessFields({ current, fields, template, disabled, change }: {
  current: Access; fields: Draft; template: boolean; disabled: boolean; change: (item: Draft) => void
}) {
  const t = useText()
  const id = useId()
  const options = ["bindDevice", "amneziaGeoOnly"] as const
  return <div className="divide-y divide-line">
    {options.map((key) => {
      const value = fields[key]
      const inherited = key === "bindDevice" ? current.templateBindDevice : current.templateAmneziaGeoOnly
      const title = t(`profileAccess.${key}`)
      return <div key={key} className="flex flex-wrap items-center justify-between gap-2 py-3">
        <Switch id={id + key} caption={title} value={value ?? inherited} disabled={disabled}
          onChange={(next) => change({ ...fields, [key]: next })} />
        {!template && <label className="flex items-center gap-2 text-sm text-muted">
          <input type="checkbox" className="accent-brand" checked={value === null} disabled={disabled}
            aria-label={title + " · " + t("profileAccess.inherit")}
            onChange={(event) => change({ ...fields, [key]: event.target.checked ? null : inherited })} />
          {t("profileAccess.inherit")}
        </label>}
      </div>
    })}
    {!template && current.bound && <div className="pt-3 text-sm text-ink">{t("profileAccess.bound")}</div>}
  </div>
}
