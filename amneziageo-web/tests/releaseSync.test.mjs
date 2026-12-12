import assert from "node:assert/strict"
import test from "node:test"
import { releaseSyncState } from "../src/components/releaseSyncState.ts"

const last = {
  downloaded: 2, skipped: 3, conflicts: 1, failed: 1,
  conflictIds: ["windows.exe"], failedIds: ["linux.deb"],
}
const initial = { automatic: false, sources: ["alpha", "beta", "alpha"], running: false, last }

test("only allowed sources appear once and sync results retain conflicts and failed files", () => {
  const view = releaseSyncState(initial, undefined, false)
  assert.deepEqual(view.sources, ["alpha", "beta"])
  assert.equal(view.mayRun, true)
  assert.equal(view.mayChange, true)
  assert.deepEqual(view.last, last)
})

test("manual and scheduled sync both lock the controls and hide stale results", () => {
  for (const [status, pending] of [[initial, "run"], [{ ...initial, running: true }, undefined]]) {
    const view = releaseSyncState(status, pending, false)
    assert.equal(view.running, true)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, false)
    assert.equal(view.last, null)
  }
})

test("a missing source prevents a download but never prevents switching off automation", () => {
  for (const automatic of [false, true]) {
    const view = releaseSyncState({ ...initial, sources: [], automatic }, undefined, false)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, automatic)
  }
})

test("a pending preference or unsaved service settings block both actions", () => {
  for (const [pending, locked] of [[{ automatic: false }, false], [undefined, true]]) {
    const view = releaseSyncState(initial, pending, locked)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, false)
    assert.equal(view.saving, !!pending)
    assert.deepEqual(view.last, last)
  }
})
