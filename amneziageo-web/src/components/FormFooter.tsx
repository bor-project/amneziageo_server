import type { ReactNode } from "react"
import { complaint } from "@/api/auth"
import { ValidationSummary } from "@/components/FormValidation"
import { RequestDetails } from "@/components/RequestProblem"
import { footer } from "@/components/styles"
import { useText } from "@/i18n"
import type { TextKey } from "@/i18n"

export function FormFooter({ children, error, word, message, details }: {
  children: ReactNode
  error?: unknown
  word?: TextKey | null
  message?: string
  details?: ReactNode
}) {
  const t = useText()
  const key = word ?? (error == null ? undefined : complaint(error))

  return <div className={footer}>
    <ValidationSummary message={message ?? (key && t(key))} details={details ?? (key && <RequestDetails error={error} word={key} />)} />
    {children}
  </div>
}
