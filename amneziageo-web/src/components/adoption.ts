import type { Adoption, Candidate, Source } from "@/api/personalAdoption"
import type { Owner } from "@/api/personal"

export function sourceKey(source: Source) {
  return `${source.protocol}:${source.id}`
}

export interface CandidateGroup {
  key: string
  profiles: Candidate[]
  conflict: Candidate["conflict"]
}

export function groupCandidates(candidates: Candidate[]) {
  const groups = new Map<string, CandidateGroup>()
  for (const profile of candidates) {
    const key = profile.protocol === "xray" ? "xray:" + profile.clientId : sourceKey(profile)
    const group = groups.get(key)
    if (group) {
      group.profiles.push(profile)
      group.conflict ??= profile.conflict
    } else {
      groups.set(key, { key, profiles: [profile], conflict: profile.conflict })
    }
  }
  return [...groups.values()]
}

export function initialSelection(groups: CandidateGroup[], initial: Source[]) {
  const requested = new Set(initial.map(sourceKey))
  const selected = new Set<string>()
  for (const group of groups) {
    for (const profile of group.profiles) {
      if (requested.delete(sourceKey(profile))) selected.add(group.key)
    }
  }
  return { selected, missing: requested.size > 0 }
}

export function filterCandidates(groups: CandidateGroup[], search: string) {
  const term = search.trim().toLowerCase()
  if (!term) return groups
  return groups.filter(({ profiles }) => profiles.some((item) =>
    [item.name, item.protocol, item.server, item.interfaceName, item.id].some((value) => value.toLowerCase().includes(term))))
}

export interface Destination {
  ownerId: string
  ownerName: string
  deviceId: string
  deviceName: string
}

export function adoptionDraft(
  owners: Owner[], destination: Destination, groups: CandidateGroup[], selected: Set<string>,
): Adoption | null {
  const { ownerId, deviceId } = destination
  const ownerName = destination.ownerName.trim()
  const deviceName = destination.deviceName.trim()
  const owner = owners.find((entry) => entry.id === ownerId)
  const device = owner?.devices.find((entry) => entry.id === deviceId)
  const newOwner = ownerId === "new"
  const newDevice = deviceId === "new"
  if (newOwner ? !newDevice || !ownerName : !owner?.enabled) return null
  if (newDevice ? !deviceName : !device?.allowed || device.revoked) return null
  const picked = groups.filter((group) => selected.has(group.key))
  if (!picked.length || picked.length !== selected.size || picked.some((group) => group.conflict)) return null
  return {
    ...newOwner ? { ownerName } : { ownerId },
    ...newDevice ? { deviceName } : { deviceId },
    profiles: picked.flatMap((group) => group.profiles.map(({ protocol, id }) => ({ protocol, id }))),
  }
}
