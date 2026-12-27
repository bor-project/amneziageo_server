import test from "node:test"
import assert from "node:assert/strict"
import { canJoinBalancer, parseMemberLimit } from "../src/components/balancerLimit.ts"

test("the server member limit accepts positive Int32 values above the original limit", () => {
  for (const value of ["1", "16", "17", " 80 ", "2147483647"]) {
    assert.equal(parseMemberLimit(value), Number(value))
  }
  for (const value of ["", " ", "0", "-1", "1.5", "1e2", "0x10", "2147483648", "abc"]) {
    assert.equal(parseMemberLimit(value), null)
  }
})

test("a full group keeps existing members selectable while refusing new ones", () => {
  const members = ["xray1", "awg1", "direct"]
  assert.equal(canJoinBalancer(members, 3), false)
  assert.equal(canJoinBalancer(members, 3, "new"), false)
  for (const name of members) {
    assert.equal(canJoinBalancer(members, 3, name), true)
  }
  assert.equal(canJoinBalancer(members, 4), true)
  assert.equal(canJoinBalancer(members, 2), false)
})

test("adding above sixteen follows the server setting and waits for it to load", () => {
  const members = Array.from({ length: 16 }, (_, index) => "xray" + index)
  assert.equal(canJoinBalancer(members), false)
  assert.equal(canJoinBalancer(members, 16), false)
  assert.equal(canJoinBalancer(members, 17), true)
})
