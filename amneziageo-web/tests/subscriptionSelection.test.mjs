import assert from "node:assert/strict"
import test from "node:test"
import { subscriptionSelection } from "../src/components/subscriptionSelection.ts"
import { xraySubscriptions } from "../src/components/xrayLinks.ts"

const views = {
  awg: "https://vpn.example:443/a/user",
  xray: "https://panel.example:8443/b/user?format=xray",
  mixed: "https://panel.example:8443/b/user?format=mixed",
}

test("both checkboxes select the supplied mixed address from either starting protocol", () => {
  for (const initial of ["awg", "xray"]) {
    const single = subscriptionSelection(views, initial, initial)
    assert.equal(single.selected, initial)
    const both = initial === "awg" ? single.toggleXray : single.toggleAwg
    assert.equal(views[both], views.mixed)
    const next = subscriptionSelection(views, initial, both)
    assert.equal(views[next.toggleAwg], views.xray)
    assert.equal(views[next.toggleXray], views.awg)
  }
})

test("a missing or empty view can never be selected by a checkbox", () => {
  for (const name of ["awg", "xray"]) {
    const single = { awg: "", xray: "", mixed: "", [name]: views[name] }
    const result = subscriptionSelection(single, name, "mixed")
    assert.deepEqual(result, { selected: name, toggleAwg: name, toggleXray: name })
  }
  const both = subscriptionSelection({ ...views, awg: "" }, "xray", "mixed")
  assert.equal(both.toggleXray, "mixed")
  assert.equal(both.toggleAwg, "xray")
})

test("a withdrawn selection falls back to the available protocol on refresh", () => {
  const changed = { ...views, xray: "", mixed: "" }
  assert.equal(subscriptionSelection(changed, "xray", "xray").selected, "awg")
  const empty = { awg: "", xray: "", mixed: "" }
  assert.equal(empty[subscriptionSelection(empty, "awg", "mixed").selected], "")
})

test("the Xray format picker never rewrites another protocol address", () => {
  const formats = xraySubscriptions(views.xray, ["trojan://demo@example.org:443?type=xhttp"])
  assert.deepEqual(formats.map((option) => option.format), ["xray", "xray-plain", "xray-json"])
  assert.equal(formats[2].url, "https://panel.example:8443/b/user?format=xray-json")
  assert.equal(views.awg, "https://vpn.example:443/a/user")
  assert.equal(views.mixed, "https://panel.example:8443/b/user?format=mixed")
})
