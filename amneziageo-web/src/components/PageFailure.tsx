import { useState } from "react"
import { AdminDetails } from "@/components/AdminDetails"
import { card, primary } from "@/components/styles"
import { useText } from "@/i18n"

export function PageFailure() {
  const t = useText()
  const [time] = useState(() => new Date().toISOString())

  return (
    <main className="mx-auto max-w-xl p-4 sm:pt-16">
      <section role="alert" className={`${card} space-y-3 p-5 text-sm text-ink`}>
        <h1 className="font-semibold">{t("page.renderFailed")}</h1>
        <p>{t("page.renderAdvice")}</p>
        <button type="button" className={primary} onClick={() => window.location.reload()}>
          {t("update.reloadPanel")}
        </button>
        <AdminDetails text={time + "\n" + t("page.renderAdmin")} />
      </section>
    </main>
  )
}
