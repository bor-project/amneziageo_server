import test from "node:test"
import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { createElement as element } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import { Provider } from "react-redux"
import { configureStore } from "@reduxjs/toolkit"
import { createServer } from "vite"
import { changed, optionsFor, sectionIds, setMode, validMtu } from "../src/components/profileSettings.ts"

test("policies cannot enable incoming traffic or force a disabled traffic hold", () => {
  assert.deepEqual(sectionIds("xray"), ["mtu", "ipv6", "routing", "hold"])
  assert.ok(sectionIds("awg").includes("inbound"))
  assert.deepEqual(optionsFor("inbound", false), ["0"])
  assert.deepEqual(optionsFor("inbound", true), ["0"])
  assert.deepEqual(optionsFor("hold", false), ["1", "0"])
  assert.deepEqual(optionsFor("hold", true), ["1"])
  const disabled = { id: "hold", required: false, value: "0" }
  const required = setMode("hold", "required", disabled)
  assert.deepEqual(required, { id: "hold", required: true, value: "1" })
  const optional = setMode("hold", "recommended", required)
  assert.equal(optional.required, false)
  assert.equal(setMode("hold", "local", optional), undefined)
})

test("MTU uses canonical values and changing a flag counts as an edit", () => {
  for (const value of ["auto", "1280", "1420", "1500"]) assert.equal(validMtu(value), true)
  for (const value of ["", "1279", "1501", "1350.0", "1.4e3", "01420"]) assert.equal(validMtu(value), false)
  const mtu = { id: "mtu", required: false, value: "1420" }
  const held = setMode("mtu", "required", mtu)
  assert.equal(held.value, mtu.value)
  assert.equal(changed([mtu], [held]), true)
  assert.equal(changed([], [mtu]), true)
  const ipv6 = setMode("ipv6", "required")
  assert.equal(changed([ipv6, mtu], [mtu, ipv6]), false)
})

test("profile controls render in both languages and omit incompatible fields", async () => {
  const vite = await createServer({
    root: fileURLToPath(new URL("../", import.meta.url)),
    server: { middlewareMode: true, hmr: false, ws: false, watch: null },
    optimizeDeps: { noDiscovery: true },
  })
  try {
    globalThis.document = { baseURI: "http://localhost/" }
    globalThis.window = { location: new URL(document.baseURI), matchMedia: () => ({ matches: false }) }
    const { SettingsFields } = await vite.ssrLoadModule("/src/components/ProfileSettingsButton.tsx")
    const { AccessFields } = await vite.ssrLoadModule("/src/components/ProfileAccessButton.tsx")
    function access(language, template, bindDevice, amneziaGeoOnly, bound = false) {
      const store = configureStore({ reducer: () => ({ ui: { language } }) })
      const current = { bindDevice, amneziaGeoOnly, templateBindDevice: true, templateAmneziaGeoOnly: false, bound }
      const fields = element(AccessFields, { current, fields: current, template, disabled: false, change() {} })
      return renderToStaticMarkup(element(Provider, { store }, fields))
    }
    const defaults = access("ru", true, false, false)
    assert.match(defaults, /Только AmneziaGeo/)
    assert.match(defaults, /Привязать к устройству/)
    assert.doesNotMatch(defaults, /По шаблону/)
    assert.equal(defaults.match(/aria-checked="false"/g).length, 2)
    const inherited = access("en", false, null, null, true)
    assert.match(inherited, /Device bound/)
    assert.match(inherited, /Use template/)
    assert.equal(inherited.match(/aria-checked="true"/g).length, 1)
    assert.equal(inherited.match(/ checked=""/g).length, 2)
    const override = access("en", false, false, true)
    assert.doesNotMatch(override, / checked=""/)
    assert.ok(override.indexOf('aria-checked="false"') < override.indexOf('aria-checked="true"'))
    const sections = [
      { id: "mtu", required: false, value: "1420" },
      { id: "hold", required: true, value: "1" },
    ]
    function render(language, protocol, disabled) {
      const store = configureStore({ reducer: () => ({ ui: { language } }) })
      const fields = element(SettingsFields, { protocol, sections, disabled, edit() {} })
      return renderToStaticMarkup(element(Provider, { store }, fields))
    }
    const awg = render("ru", "awg", true)
    assert.match(awg, /Входящие подключения из VPN/)
    assert.match(awg, /Рекомендовано/)
    assert.match(awg, /Обязательно/)
    assert.match(awg, /value="1420"/)
    assert.equal(awg.match(/ disabled=""/g).length, 8)
    const xray = render("en", "xray", false)
    assert.doesNotMatch(xray, /Incoming connections| disabled=""/)
    for (const label of ["Routing", "IPv6", "MTU", "Required", "Client choice", "Recommended"]) {
      assert.ok(xray.includes(label), label)
    }
  } finally {
    delete globalThis.window
    delete globalThis.document
    await vite.close()
  }
})
