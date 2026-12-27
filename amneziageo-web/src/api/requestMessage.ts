import axios from "axios"
import type { Text, TextKey } from "@/i18n"

export function requestMessage(t: Text, key: TextKey, error: unknown) {
  if (key !== "xrayRouting.errorIncompatible" || !axios.isAxiosError(error)) { return t(key) }
  const { detail, reason: issue } = error.response?.data ?? {}
  if (typeof detail !== "string" || !detail || typeof issue !== "string") { return t(key) }
  const action = issue === "proxy-choice" ? "xrayRouting.proxyConflict"
    : issue === "empty-target" ? "xrayRouting.emptyTarget" : key
  return detail + " · " + t(action)
}
