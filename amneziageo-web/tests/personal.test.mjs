import test from "node:test"
import assert from "node:assert/strict"
import {
  choicesByServer, combined, deviceStatus, legacyFilters, nameTaken, ownerDraft, queuedProfiles,
  replaceChoice, sameOptions, selecting, targetKey, templateCounts, updateRank,
} from "../src/components/personal.ts"

const awg = { protocol: "awg", serverId: "A", interfaceId: "1", priority: 0 }
const other = { ...awg, serverId: "B", priority: null }
const xray = { protocol: "xray", serverId: "A", interfaceId: "2", priority: 1 }
const original = { id: null, selection: [awg, xray] }
const basic = { id: "amy", name: "Amy", stamp: "v1", enabled: true, published: true, templateId: null,
  deviceLimit: 2, included: [], excluded: [], devices: [], title: "title", effective: [awg, xray] }

test("client draft sends current settings and keeps server-only state out", () => {
  const draft = ownerDraft(basic)
  assert.deepEqual(Object.keys(draft).sort(), [
    "deviceLimit", "enabled", "excluded", "included", "kind", "name", "ownerId", "published", "routesOnDemand", "stamp", "templateId",
  ])
  assert.equal(ownerDraft({ ...basic, routesOnDemand: true }).routesOnDemand, true)
  assert.equal(ownerDraft({ ...basic, routesOnDemand: false }).routesOnDemand, false)
  assert.equal(draft.ownerId, "amy")
  assert.equal(draft.templateId, null)
  assert.equal(draft.stamp, "v1")
})

test("existing imported duplicate names allow settings changes but new collisions are rejected", () => {
  const others = [basic, { id: "2", name: "AMY" }, { id: "3", name: "Kate" }]
  assert.equal(nameTaken(others, ownerDraft(basic), "Amy"), false)
  assert.equal(nameTaken(others, ownerDraft(basic), " kate "), true)
  assert.equal(nameTaken(others, { ownerId: "4", name: "" }, " AMY"), true)
  assert.equal(nameTaken(others, ownerDraft(basic), "Sam"), false)
})

test("same interface on another server remains distinct and restoring the template removes overrides", () => {
  const draft = ownerDraft(basic)
  const smaller = replaceChoice(draft, original, awg, undefined)
  const mixed = replaceChoice(smaller, original, other, null)
  assert.deepEqual(combined(original, mixed), [xray, other])
  assert.deepEqual(combined(original, draft), [awg, xray])
  assert.deepEqual(mixed.excluded, [{ serverId: "A", protocol: "awg", interfaceId: "1" }])
  const restored = replaceChoice(replaceChoice(mixed, original, awg, 0), original, other, undefined)
  assert.deepEqual(restored, draft)
})

test("swapping primary and backup keeps unique priorities and the original template intact", () => {
  const before = original.selection
  const swap = updateRank(before, before, xray, 0, selecting)
  assert.equal(sameOptions(before, swap), false)
  assert.deepEqual(swap.map((item) => item.priority), [1, 0])
  assert.equal(sameOptions(before, updateRank(swap, swap, awg, 0, selecting)), true)
  const draft = updateRank(ownerDraft(basic), before, awg, 1, (current, target, priority) =>
    replaceChoice(current, original, target, priority))
  assert.equal(sameOptions(combined(original, draft), swap), true)
  assert.equal(awg.priority, 0)
  assert.equal(xray.priority, 1)
})

test("unknown saved targets remain visible once for retirement", () => {
  const rows = choicesByServer([{ ...awg, name: "VPN", available: true }], [awg, other, xray, other])
  assert.deepEqual(rows.map((group) => group.map(targetKey)), [[targetKey(awg), targetKey(xray)], [targetKey(other)]])
  assert.equal(rows[1][0].available, false)
  assert.equal(rows[0][0].name, "VPN")
})

test("only applied versions without pending work are current", () => {
  const item = { allowed: true, publishedRevision: 4, appliedRevision: 4, profiles: [{ action: "keep", allowed: true, available: true }] }
  assert.equal(deviceStatus(item), "updated")
  assert.equal(deviceStatus({ ...item, awaitingPublication: true }), "waiting")
  assert.equal(deviceStatus({ ...item, publishedRevision: 0, appliedRevision: 0 }), "waiting")
  assert.equal(deviceStatus({ ...item, appliedRevision: 3 }), "awaitingAck")
  assert.equal(deviceStatus({ ...item, profiles: [{ action: "update" }] }), "waiting")
  assert.equal(deviceStatus({ ...item, allowed: false }), "requested")
  assert.equal(deviceStatus({ ...item, allowed: false, revoked: true }), "revoked")
})

test("an unavailable inbound changes device status but does not fabricate a queued job", () => {
  const item = { allowed: true, publishedRevision: 4, appliedRevision: 4, profiles: [
    { action: "keep", allowed: true, available: false },
  ] }
  assert.equal(deviceStatus(item), "offlineInput")
  assert.deepEqual(queuedProfiles({ owners: [{ ...basic, devices: [item] }] }), [])
  assert.equal(deviceStatus({ ...item, profiles: [{ action: "keep", allowed: false, available: false }] }), "updated")
})

test("template owner counts include the default template and do not count devices", () => {
  const counts = templateCounts([basic, { id: "2", templateId: 7 }, { id: "3", templateId: 7, devices: [{}, {}] }])
  assert.equal(counts.get(0), 1)
  assert.equal(counts.get(7), 2)
})

test("queued revocations stay visible and retiring profiles do not appear twice", () => {
  const device = { revoked: true, profiles: [
    { ...awg, action: "revoke", retiring: true }, { ...other, action: "keep" }, { ...xray, action: "create" },
  ] }
  const queue = queuedProfiles({ owners: [{ ...basic, devices: [device] }] })
  assert.deepEqual(queue.map((job) => job.profile.action), ["revoke", "create"])
})

test("legacy bookmarks preserve AWG filters without catching personal client filters", () => {
  for (const search of ["?config=1", "?template=none", "?find=ABC", "?online=1"]) {
    assert.equal(legacyFilters(new URLSearchParams(search)), true)
  }
  assert.equal(legacyFilters(new URLSearchParams("?plan=default&name=amy")), false)
  assert.equal(legacyFilters(new URLSearchParams()), false)
})
