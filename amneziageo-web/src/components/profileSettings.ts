export type Protocol = "awg" | "xray"
export type SectionId = "mtu" | "ipv6" | "routing" | "hold" | "inbound"
export interface Section {
  id: SectionId
  required: boolean
  value: string
}

export interface ProfileSettings {
  revision: number
  sections: Section[]
}

export function sectionIds(protocol: Protocol): SectionId[] {
  const ids: SectionId[] = ["mtu", "ipv6", "routing", "hold"]
  if (protocol === "awg") ids.push("inbound")
  return ids
}

export function optionsFor(id: SectionId, required: boolean) {
  switch (id) {
    case "mtu": return ["auto", "manual"]
    case "ipv6": return ["auto", "on", "off"]
    case "inbound": return ["0"]
    case "hold": return required ? ["1"] : ["1", "0"]
    case "routing": return ["1", "0"]
  }
}

export function setMode(id: SectionId, mode: string, previous?: Section): Section | undefined {
  if (mode === "local") return
  const required = mode === "required"
  const choices = optionsFor(id, required)
  const value = previous && (id === "mtu" || choices.includes(previous.value)) ? previous.value : choices[0]
  return { id, required, value }
}

export function validMtu(value: string) {
  return value === "auto" || (/^\d{4}$/.test(value) && Number(value) >= 1280 && Number(value) <= 1500)
}

export function changed(current: Section[], saved: Section[]) {
  return current.length !== saved.length || current.some((one) =>
    !saved.some((old) => old.id === one.id && old.value === one.value && old.required === one.required))
}
