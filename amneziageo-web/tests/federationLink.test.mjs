import assert from "node:assert/strict"
import test from "node:test"
import { federationLinkState } from "../src/components/federationWords.ts"

const exchange = { enabled: true, lastSuccessAt: "2026-12-12T10:00:00Z", error: null }

test("link observations take precedence over a successful or failed catalog exchange", () => {
  const link = { enabled: true, status: "offline" }
  assert.equal(federationLinkState({ link, exchange }).text, "federation.exchangeUnreachable")
  const online = federationLinkState({ link: { ...link, status: "online" }, exchange: { ...exchange, error: "unauthorized" } })
  assert.equal(online.text, "federation.online")
  assert.equal(online.allowed, true)
})

test("neither a remote check nor an old success can re-enable a link", () => {
  for (const [status, enabled, text, canCheck] of [
    ["disabled", false, "federation.disabled", false],
    ["online", false, "federation.disabled", false],
    ["remote-disabled", true, "federation.remoteDisabled", true],
    ["revoked", true, "federation.revoked", false],
    ["revoked", false, "federation.revoked", false],
  ]) {
    const view = federationLinkState({ link: { status, enabled }, exchange })
    assert.equal(view.text, text)
    assert.equal(view.canCheck, canCheck)
    assert.equal(view.allowed, false)
    assert.equal(view.canEnable, status !== "revoked")
  }
})

test("legacy status and unsupported checks preserve exchange controls", () => {
  const legacy = federationLinkState({ exchange })
  assert.equal(legacy.allowed, true)
  assert.equal(legacy.canCheck, false)
  assert.equal(legacy.canEnable, false)
  assert.equal(legacy.text, "federation.exchangeReady")
  for (const status of ["pending", "unsupported"]) {
    const state = federationLinkState({ link: { status, enabled: true }, exchange })
    assert.equal(state.allowed, true)
    assert.equal(state.canEnable, true)
    assert.equal(state.canCheck, true)
    assert.notEqual(state.text, "federation.online")
  }
})
