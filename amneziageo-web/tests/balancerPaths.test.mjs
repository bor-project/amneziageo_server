import test from "node:test"
import assert from "node:assert/strict"
import { selectBalancerPath } from "../src/components/balancerPaths.ts"

const xray = { name: "exit", kind: "xray" }

test("adding Xray to a new group or a mixed group sends no proxy for it", () => {
  const first = selectBalancerPath({ members: [] }, 0, xray, "")
  assert.deepEqual(first, { members: ["exit"], proxyChoices: {} })
  const awg = selectBalancerPath({ members: [] }, 0, { name: "awg", kind: "wg" }, "")
  const mixed = selectBalancerPath(awg, 1, xray, "")
  assert.deepEqual(mixed, { members: ["awg", "exit"], proxyChoices: { awg: "" } })
  assert.deepEqual(awg.members, ["awg"])
})

test("reselecting Xray clears its stale proxy and keeps the selected AWG path", () => {
  const draft = { members: ["exit", "tun"], proxyChoices: { exit: "", tun: "configured" } }
  const mixed = selectBalancerPath(draft, 0, xray, "")
  assert.deepEqual(mixed.proxyChoices, { tun: "configured" })
  const switched = selectBalancerPath(mixed, 1, { name: "tun", kind: "ws" }, "advertised")
  assert.deepEqual(switched.proxyChoices, { tun: "advertised" })
  const local = selectBalancerPath(switched, 2, { name: "direct", kind: "local" }, "")
  assert.deepEqual(local.proxyChoices, switched.proxyChoices)
})
