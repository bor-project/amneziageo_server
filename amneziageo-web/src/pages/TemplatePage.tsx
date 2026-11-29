import { Navigate, useNavigate, useParams } from "react-router-dom"
import { complaint } from "@/api/auth"
import {
  draftOf,
  freshTemplate,
  useAddTemplate,
  useChangeTemplate,
  useRefreshTemplate,
  useTemplates,
} from "@/api/templates"
import { HeadActions } from "@/components/Section"
import { TemplateForm } from "@/components/TemplateForm"
import { useTail } from "@/components/crumbs"
import { useEditorRevision } from "@/components/EditorExit"
import { secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { useSpot } from "@/store/spots"

export function TemplatePage() {
  const t = useText()
  const navigate = useNavigate()
  const { templateId } = useParams()
  const templates = useTemplates()
  const add = useAddTemplate()
  const [revision, restart] = useEditorRevision()
  const change = useChangeTemplate()
  const refresh = useRefreshTemplate()
  const held = templateId === undefined ? undefined : templates.data?.find((one) => one.id === Number(templateId))
  const back = useSpot("/clients/templates")

  useTail(held === undefined ? [{ label: t("templates.newTitle") }] : [{ label: held.name }])

  if (templateId === undefined) {
    return (
      <TemplateForm
        start={freshTemplate}
        pending={add.isPending}
        error={add.error}
        key={`new:${revision}`}
        onSave={(draft, leave) => void add.mutateAsync(draft).then((made) => leave(() => navigate(`/clients/templates/${made.id}/edit`, { replace: true }))).catch(() => undefined)}
        onCancel={() => { add.reset(); restart() }}
        onClose={() => navigate(back)}
      />
    )
  }

  if (held === undefined) {
    return templates.data === undefined ? (
      <div className="mt-4 text-sm text-muted">{t("templates.loading")}</div>
    ) : (
      <Navigate to={back} replace />
    )
  }

  return (
    <div>
      <HeadActions>
        <button
          type="button"
          onClick={() =>
            void add
              .mutateAsync({ ...draftOf(held), name: t("templates.copyName", { name: held.name }), clients: [] })
              .then((made) => navigate(`/clients/templates/${made.id}/edit`))
          }
          disabled={add.isPending}
          className={`flex h-10 items-center ${secondary}`}
        >
          {t("templates.duplicate")}
        </button>
        {held.entries.length > 0 && (
          <button
            type="button"
            onClick={() => refresh.mutate(held.id)}
            disabled={refresh.isPending}
            className={`flex h-10 items-center ${secondary}`}
          >
            {refresh.isPending ? t("templates.refreshing") : t("templates.refresh")}
          </button>
        )}
      </HeadActions>

      {refresh.error !== null && <div className="mt-2 text-sm text-alarm">{t(complaint(refresh.error))}</div>}
      {add.error !== null && <div className="mt-2 text-sm text-alarm">{t(complaint(add.error))}</div>}

      <TemplateForm
        key={`${held.id}:${revision}`}
        start={draftOf(held)}
        held={held}
        pending={change.isPending}
        error={change.error}
        onSave={(draft) => void change.mutateAsync({ id: held.id, draft }).then(restart).catch(() => undefined)}
        onCancel={() => { change.reset(); restart() }}
        onClose={() => navigate(back)}
        onRemove={() => navigate(`/clients/templates/${held.id}/delete`)}
      />
    </div>
  )
}
