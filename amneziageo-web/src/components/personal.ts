import type { AccessTemplate, Device, Directory, Endpoint, Owner, OwnerDraft, Profile, Selection, Target } from "@/api/personal"
import type { PersonalGrants } from "@/api/personalGrants"

export function targetKey({ serverId, protocol, interfaceId }: Target) {
  return `${serverId}:${protocol}:${interfaceId}`
}

export function endpointOf(choices: Endpoint[], item: Target): Endpoint {
  return choices.find((row) => targetKey(row) === targetKey(item)) ?? {
    ...targetOf(item), server: item.serverId, name: item.interfaceId, transport: "", local: false, available: false,
  }
}

export function targetOf({ serverId, protocol, interfaceId }: Target): Target {
  return { serverId, protocol, interfaceId }
}

export function selecting(selection: Selection[], item: Target, priority: number | null | undefined) {
  const others = selection.filter((row) => targetKey(row) !== targetKey(item))
  if (priority === undefined) return others
  return [...others, { ...targetOf(item), priority }]
}

export function selected(selection: Selection[], item: Target) {
  return selection.find((row) => targetKey(row) === targetKey(item))
}

export function combined(template: AccessTemplate, draft: Pick<Owner, "included" | "excluded">) {
  const result = new Map(template.selection.map((item) => [targetKey(item), item]))
  for (const item of draft.included) result.set(targetKey(item), item)
  for (const item of draft.excluded) result.delete(targetKey(item))
  return [...result.values()]
}

export function replaceChoice(draft: OwnerDraft, template: AccessTemplate, item: Target, priority: number | null | undefined): OwnerDraft {
  const original = selected(template.selection, item)
  const included = selecting(draft.included, item, original?.priority === priority ? undefined : priority)
  const excluded = draft.excluded.filter((row) => targetKey(row) !== targetKey(item))
  if (original && priority === undefined) excluded.push(targetOf(item))
  return { ...draft, included, excluded }
}

export function ownerDraft(owner: Owner): OwnerDraft {
  const { id, name, templateId, stamp, deviceLimit, enabled, published, routesOnDemand, included, excluded } = owner
  const draft: OwnerDraft = {
    kind: "owner", ownerId: id, name, templateId, stamp, deviceLimit, enabled, published, routesOnDemand, included, excluded,
  }
  const manual = adoptedProfiles(owner).map(({ profile }) => profile)
  return withAdoptedPriorities(draft, manual, owner.effective, manual)
}

export function withAdoptedPriorities(
  draft: OwnerDraft,
  profiles: Profile[],
  effective: Selection[],
  priorities = draft.adoptedPriorities ?? [],
) {
  const targets = new Map(profiles.filter((item) => item.provisioned).map((item) => [targetKey(item), item]))
  if (!targets.size) return draft
  for (const item of effective) targets.delete(targetKey(item))
  const adoptedPriorities = [...targets.values()].map((item) => ({
    ...targetOf(item), priority: selected(priorities, item)?.priority ?? null,
  }))
  return { ...draft, adoptedPriorities }
}

export function nameTaken(owners: Owner[], original: OwnerDraft, name: string) {
  const key = name.trim().toLowerCase()
  return key !== original.name.trim().toLowerCase() &&
    owners.some((item) => item.id !== original.ownerId && item.name.trim().toLowerCase() === key)
}

export function sameOptions(first: Selection[], second: Selection[]) {
  return first.length === second.length && first.every((one) => selected(second, one)?.priority === one.priority)
}

export function nextBackup(selection: Selection[]) {
  const used = new Set(selection.map((item) => item.priority))
  let rank = 1
  while (used.has(rank)) rank++
  return rank
}

export function byPriority(selection: Selection[]) {
  return [...selection].sort((a, b) => (a.priority ?? Number.MAX_SAFE_INTEGER) - (b.priority ?? Number.MAX_SAFE_INTEGER))
}

export function updateRank<T>(
  draft: T,
  selection: Selection[],
  item: Target,
  rank: number | null | undefined,
  change: (draft: T, item: Target, priority: number | null | undefined) => T,
) {
  const other = rank == null ? undefined : selection.find((one) => one.priority === rank)
  if (other && targetKey(other) !== targetKey(item)) {
    const previous = selected(selection, item)?.priority
    const replacement = previous ?? (rank === 0 ? nextBackup(selection) : null)
    draft = change(draft, other, replacement)
  }
  return change(draft, item, rank)
}

export function updateOwnerRank(
  draft: OwnerDraft,
  template: AccessTemplate,
  item: Target,
  rank: number | null | undefined,
  manual = false,
) {
  const selection = combined(template, draft)
  const assigned = draft.adoptedPriorities ?? []
  return updateRank(draft, [...selection, ...assigned], item, rank, (current, target, priority) => {
    if (selected(assigned, target) && (manual || targetKey(target) !== targetKey(item))) {
      return { ...current, adoptedPriorities: selecting(current.adoptedPriorities ?? [], target, priority) }
    }
    return replaceChoice(current, template, target, priority)
  })
}

export function choicesByServer(interfaces: Endpoint[], saved: Target[]) {
  const choices = new Map(interfaces.map((item) => [targetKey(item), item]))
  for (const item of saved) {
    if (!choices.has(targetKey(item))) choices.set(targetKey(item), endpointOf([], item))
  }
  const groups = new Map<string, Endpoint[]>()
  for (const entry of choices.values()) {
    const group = groups.get(entry.serverId)
    if (group) group.push(entry)
    else groups.set(entry.serverId, [entry])
  }
  return [...groups.values()]
}

export function grantPlan(saved: PersonalGrants, toggled: Set<string>) {
  const local = saved.interfaces.filter((item) => item.local)
  const choices = choicesByServer(local, saved.selected).flat()
  const original = new Set(saved.selected.map(targetKey))
  const rows = choices.map((item) => {
    const key = targetKey(item)
    const granted = original.has(key)
    const allowed = granted || (saved.canGrant && item.available && item.local)
    const checked = allowed && (granted !== toggled.has(key))
    return { key, item, allowed, checked, granted }
  })
  const selected = rows.filter((row) => row.checked).map((row) => targetOf(row.item))

  return {
    rows,
    added: rows.filter((row) => row.checked && !row.granted),
    removed: rows.filter((row) => row.granted && !row.checked),
    change: { pairedAt: saved.pairedAt, revision: saved.revision, selected },
  }
}

export function pending(profile: Profile) {
  return profile.action !== "keep" || profile.retiring
}

export function deviceStatus(device: Device) {
  if (device.revoked) return "revoked"
  if (!device.allowed) return "requested"
  if (device.bound === false) return "unbound"
  if (device.profiles.some((item) => item.allowed && !item.available && !pending(item))) return "offlineInput"
  if (device.awaitingPublication || !device.publishedRevision || device.profiles.some(pending)) return "waiting"
  return device.appliedRevision === device.publishedRevision ? "updated" : "awaitingAck"
}

export function adoptedProfiles(owner: Owner) {
  return owner.devices.flatMap((device) =>
    device.profiles.filter((item) => item.adopted && item.allowed && !item.retiring)
      .map((profile) => ({ device, profile })))
}

export function subscriptionTargets(owner: Owner) {
  const targets = new Map(owner.effective.map((target) => [targetKey(target), target]))
  for (const { profile } of adoptedProfiles(owner)) targets.set(targetKey(profile), profile)
  return [...targets.values()]
}

export function queuedProfiles(data: Directory) {
  return data.owners.flatMap((owner) => owner.devices.flatMap((device) =>
    device.profiles.filter(pending).map((profile) => ({ owner, device, profile }))))
}

export function legacyFilters(params: URLSearchParams) {
  return ["find", "config", "template", "online"].some((key) => params.has(key))
}

export function templateCounts(owners: Owner[]) {
  const counts = new Map<number, number>()
  for (const owner of owners) {
    const id = owner.templateId ?? 0
    counts.set(id, (counts.get(id) ?? 0) + 1)
  }
  return counts
}
