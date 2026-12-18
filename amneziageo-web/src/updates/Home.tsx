import { RequestProblem } from "@/components/RequestProblem"
import { useState } from "react"
import { useQuery } from "@tanstack/react-query"
import type { StoreStatus } from "@/api/clientUpdates"
import { useFailure } from "@/api/failure"
import { ReleaseStorage } from "@/components/ReleaseStorage"
import { ReleaseList } from "@/components/ReleaseList"
import { ReleaseSync } from "@/components/ReleaseSync"
import { Part, Shown } from "@/components/fields"
import { field, label, secondary } from "@/components/styles"
import { useText } from "@/i18n"
import { copyText } from "@/qr"
import { http, releases } from "./http"

export function Home() {
  const t = useText()
  const status = useQuery({
    queryKey: ["updates-status"],
    queryFn: async () => (await http.get<StoreStatus>("/status")).data,
  })
  const failed = useFailure(status)
  const [copied, setCopied] = useState(false)
  const url = `${window.location.origin}${releases}`

  async function copy() {
    setCopied(await copyText(url))
  }

  return (
    <div className="mt-4 flex flex-col gap-4">
      <Part title={t("updates.server")}>
        <div className="sm:col-span-2">
          <label className={label} htmlFor="updates-address">
            {t("updates.address")}
          </label>
          <div className="mt-1 flex gap-2">
            <input id="updates-address" value={url} readOnly className={`min-w-0 flex-1 ${field}`} />
            <button type="button" className={secondary} onClick={() => void copy()}>
              {copied ? t("clientUpdates.copied") : t("clientUpdates.copy")}
            </button>
          </div>
        </div>

        <div className="sm:col-span-2">
          <Shown id="updates-directory" caption={t("clientUpdates.directory")} value={status.data?.directory ?? ""} />
          {status.data !== undefined && <ReleaseStorage status={status.data} />}
          {failed !== null && <div className="mt-1 text-xs text-alarm"><RequestProblem error={failed} /></div>}
        </div>
      </Part>

      <ReleaseSync disabled={false} />

      <div className="mt-5">
        <ReleaseList may />
      </div>
    </div>
  )
}
