import test from "node:test"
import assert from "node:assert/strict"
import { grantPlan, targetKey, targetOf } from "../src/components/personal.ts"

const awg = { serverId: "A", protocol: "awg", interfaceId: "1", name: "office", available: true, local: true }
const xray = { ...awg, protocol: "xray", interfaceId: "2", name: "private" }
const remote = { ...awg, serverId: "B", local: false }
const missing = { ...awg, interfaceId: "3" }
const paused = { ...awg, interfaceId: "4", available: false }
const initial = {
  revision: "v1", pairedAt: "2026-12-28T00:00:00Z", selected: [], canGrant: true, pendingRevocations: 0,
  interfaces: [awg, xray, remote, paused],
}

test("no default grants and a linked interface cannot be delegated to another server", () => {
  const clean = grantPlan(initial, new Set())
  assert.deepEqual(clean.change.selected, [])
  assert.deepEqual(clean.rows.map((row) => row.item), [awg, xray, paused])
  const plan = grantPlan(initial, new Set([remote, paused, xray].map(targetKey)))
  assert.deepEqual(plan.added.map((row) => row.item), [xray])
  assert.deepEqual(plan.removed, [])
  assert.deepEqual(plan.change, { pairedAt: initial.pairedAt, revision: initial.revision, selected: [targetOf(xray)] })
})

test("grant changes preserve the original pairing and contain no interface metadata", () => {
  const saved = { ...initial, selected: [targetOf(awg)] }
  const plan = grantPlan(saved, new Set([awg, xray].map(targetKey)))
  assert.deepEqual(plan.added.map((row) => row.item), [xray])
  assert.deepEqual(plan.removed.map((row) => row.item), [awg])
  assert.deepEqual(plan.change, { pairedAt: initial.pairedAt, revision: "v1", selected: [targetOf(xray)] })
  assert.deepEqual(saved.selected, [targetOf(awg)])
})

test("a missing or paused interface remains granted until explicitly removed", () => {
  const saved = { ...initial, selected: [paused, missing].map(targetOf) }
  const retained = grantPlan(saved, new Set([targetKey(xray)]))
  assert.deepEqual(retained.change.selected, [xray, paused, missing].map(targetOf))
  const removed = grantPlan(saved, new Set([missing, paused].map(targetKey)))
  assert.deepEqual(removed.change.selected, [])
  assert.deepEqual(removed.removed.map((row) => row.key), [paused, missing].map(targetKey))
})

test("a disabled link permits revocations only", () => {
  const saved = { ...initial, canGrant: false, selected: [targetOf(awg)] }
  const plan = grantPlan(saved, new Set([awg, xray].map(targetKey)))
  assert.deepEqual(plan.change.selected, [])
  assert.deepEqual(plan.added, [])
  assert.deepEqual(plan.removed.map((row) => row.item), [awg])
})
