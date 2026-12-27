import { useNavigate } from "react-router-dom"
import { useXrayStatus } from "@/api/xray"
import { EditorClose } from "@/components/EditorExit"
import { Part, Shown } from "@/components/fields"
import { RequestProblem } from "@/components/RequestProblem"
import { secondary } from "@/components/styles"
import { useText } from "@/i18n"

export function XraySettings() {
  const t = useText()
  const navigate = useNavigate()
  const status = useXrayStatus()
  const core = status.data

  return <div className="mt-4 flex flex-col gap-4">
    <EditorClose onClose={() => navigate("/settings")} pending={false} />
    <Part title="Xray-core">
      {status.isPending && <span role="status">{t("page.loading")}</span>}
      {status.error && <div role="alert" className="sm:col-span-2"><RequestProblem error={status.error} /></div>}
      {core && !status.error && <>
        <Shown id="xray-version" caption={t("releases.version")} value={core.coreVersion || "—"} />
        <Shown id="xray-state" caption={t("xray.core")} value={t(`xray.${core.coreState}`)} />
        {(core.coreState === "missing" || core.coreState === "error") && <div role="alert" className="sm:col-span-2">
          <RequestProblem word={core.coreState === "missing" ? "xray.error.missing" : "xray.error.failed"} />
        </div>}
      </>}
      <div className="sm:col-span-2">
        <button type="button" className={secondary} disabled={status.isFetching} onClick={() => void status.refetch()}>
          {t("xrayClient.refresh")}
        </button>
      </div>
    </Part>
  </div>
}
