import { useQuery } from "@tanstack/react-query"
import { client } from "./client"

export interface XrayStatus {
  coreVersion: string
  coreState: "running" | "stopped" | "missing" | "error"
  runningInbounds: number
}

export const xrayStatusKey = ["xray", "status"]

export function useXrayStatus() {
  return useQuery({
    queryKey: xrayStatusKey,
    queryFn: async ({ signal }) => (await client.get<XrayStatus>("/xray/status", { signal })).data,
    retry: false,
    refetchOnWindowFocus: true,
  })
}
