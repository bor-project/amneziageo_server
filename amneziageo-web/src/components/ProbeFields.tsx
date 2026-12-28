import { Count, Line, Pick } from "@/components/fields"
import { parseProbe, probeLabel, probeTypes, probeValue, switchProbe, type ProbeType } from "@/components/probeTarget"
import { useText } from "@/i18n"

const samples = { dns: "1.1.1.1", tcp: "1.1.1.1:443", http: "192.0.2.1:80/health", https: "1.1.1.1:443/" }

export function ProbeFields({ id, probe, every, onProbe, onEvery, disabled, xray = false }: {
  id: string
  probe: string
  every: number
  onProbe: (value: string) => void
  onEvery: (value: number) => void
  disabled: boolean
  xray?: boolean
}) {
  const t = useText()
  const { type, target } = parseProbe(probe)
  return <>
    <Pick id={id + "-type"} caption={t("outbounds.probeType")} value={type} disabled={disabled}
      onChange={(next) => onProbe(switchProbe(probe, next as ProbeType))}>
      {probeTypes.map((option) => <option key={option} value={option}>{probeLabel(option, xray, t)}</option>)}
    </Pick>
    <Count id={id + "-every"} caption={t("outbounds.probeEvery")} value={every} onChange={onEvery} disabled={disabled} />
    <Line id={id} caption={t(type === "dns" ? "outbounds.probeServer" : "outbounds.probeTarget")}
      placeholder={xray && type === "tcp" ? "192.0.2.1:22" : samples[type]} value={target} disabled={disabled} wide
      onChange={(next) => onProbe(probeValue(type, next))} />
  </>
}
