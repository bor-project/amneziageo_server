import test from "node:test"
import assert from "node:assert/strict"
import { balanceLabel, balanceLabels, memberWeight, savedWeights, validWeight } from "../src/components/balanceStrategy.ts"
import { en } from "../src/i18n/en.ts"
import { ru } from "../src/i18n/ru.ts"

test("the editor offers seven distinct localized strategies and keeps legacy aliases read-only", () => {
  const values = ["priority", "random", "best", "round-robin", "sticky-client", "weighted", "least-load"]
  assert.deepEqual(Object.keys(balanceLabels), values)
  for (const language of [en, ru]) {
    const labels = values.map((value) => language[balanceLabel(value)])
    assert.equal(labels.every((text) => typeof text === "string" && text.length > 0), true)
    assert.equal(new Set(labels).size, values.length)
  }
  for (const old of ["round", "sticky"]) {
    assert.equal(balanceLabel(old), balanceLabel("priority"))
  }
  assert.equal(balanceLabel("other"), "outbounds.unknown")
})

test("member weights accept whole numbers from 1 to 100 and reject a cleared input", () => {
  for (const value of [1, 25, 100]) { assert.equal(validWeight(value), true) }
  for (const value of [Number.NaN, Number.POSITIVE_INFINITY, 0, -1, 101, 2.5, "12", null]) {
    assert.equal(validWeight(value), false)
  }
})

test("weights stay with members across reordering and default to one for new members", () => {
  const pool = { strategy: "weighted", members: ["xray", "awg"], weights: { xray: 7, awg: 3 } }
  assert.deepEqual(savedWeights(pool), { xray: 7, awg: 3 })
  assert.deepEqual(savedWeights({ ...pool, members: ["awg", "xray"] }), { awg: 3, xray: 7 })
  assert.deepEqual(savedWeights({ ...pool, members: ["awg", "direct"] }), { awg: 3, direct: 1 })
  assert.deepEqual(savedWeights({ strategy: "weighted", members: ["xray"] }), { xray: 1 })
  assert.equal(memberWeight(pool, "constructor"), 1)
  assert.equal(memberWeight(pool, "__proto__"), 1)
  assert.deepEqual(pool.weights, { xray: 7, awg: 3 })
})

test("switching away from Weighted never submits stale weights", () => {
  for (const strategy of Object.keys(balanceLabels).filter((value) => value !== "weighted")) {
    assert.deepEqual(savedWeights({ strategy, members: ["awg"], weights: { awg: 22 } }), {})
  }
})
