import test from "node:test"
import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { createElement as element } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import { Provider } from "react-redux"
import { MemoryRouter } from "react-router-dom"
import { configureStore } from "@reduxjs/toolkit"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createServer } from "vite"

const inbound = { id: "in-1", inboundId: 7, name: "First", mode: "managed", protocol: "vless", enabled: false }
const panel = { panelId: "local", coreState: "running", canCreate: true, items: [] }
const configuration = { id: 21, name: "Local", isEnabled: false }
const admin = ["state:read", "clients:write", "interfaces:write"]
const operator = ["state:read", "clients:write"]
const reader = ["state:read"]

test("client creation in protocol tabs", async (t) => {
  const vite = await createServer({
    root: fileURLToPath(new URL("../", import.meta.url)),
    server: { middlewareMode: true, hmr: false, ws: false, watch: null },
    optimizeDeps: { noDiscovery: true },
    plugins: [{
      name: "test-viewport",
      load(id) {
        if (id.endsWith("/src/theme/width.ts")) {
          return "export const wideQuery = 'wide'; export const useAbove = () => window.matchMedia(wideQuery).matches"
        }
      },
    }],
  })
  const cache = new QueryClient()
  t.after(async () => {
    cache.clear()
    await vite.close()
    delete globalThis.window
    delete globalThis.document
  })
  globalThis.document = { baseURI: "http://localhost/" }
  globalThis.window = { location: new URL(document.baseURI), matchMedia: () => ({ matches: true }) }
  const { Clients } = await vite.ssrLoadModule("/src/pages/Clients.tsx")
  const { XrayClients } = await vite.ssrLoadModule("/src/components/XrayClients.tsx")

  function render(view, { language = "ru", scopes = admin, search = "", state } = {}) {
    const store = configureStore({ reducer: () => ({
      ui: { language }, auth: { user: { scopes } }, spots: { query: {} },
    }) })
    const pathname = view === Clients ? "/clients/awg" : "/clients/xray"
    const initialEntries = [{ pathname, search, state }]
    return renderToStaticMarkup(element(Provider, { store }, element(QueryClientProvider, { client: cache },
      element(MemoryRouter, { initialEntries }, element(view)))))
  }

  function inventory(items, manager = true) {
    cache.setQueryData(["xray", "interfaces", manager], { ...panel, items })
  }

  await t.test("waiting for inventory never offers an empty picker or a create action", () => {
    cache.setQueryData(["clients"], [])
    cache.setQueryData(["xray", "accounts"], [])
    for (const view of [Clients, XrayClients]) {
      const html = render(view)
      assert.match(html, /Загружаю/)
      assert.doesNotMatch(html, /Клиентов нет|Создать|Добавить|<select/)
    }
  })

  await t.test("without eligible interfaces there is only one protocol-specific link", () => {
    cache.setQueryData(["clients"], [])
    cache.setQueryData(["xray", "accounts"], [])
    cache.setQueryData(["components"], { amnezia: { installed: true } })
    cache.setQueryData(["configs"], [])
    inventory([{ ...inbound, mode: "observed" }, { ...inbound, pendingAction: "create" },
      { ...inbound, protocol: null }, { ...inbound, inboundId: null }])
    const awg = render(Clients)
    const xray = render(XrayClients)
    assert.match(awg, /href="\/interfaces\/new"[^>]*>.*Создать интерфейс AmneziaWG/)
    assert.match(xray, /href="\/interfaces\/xray\/new"[^>]*>.*Создать интерфейс Xray/)
    for (const html of [awg, xray]) {
      assert.equal(html.match(/<a /g)?.length, 1)
      assert.doesNotMatch(html, /<button|<select|Добавить клиента|Выберите клиента/)
    }
    assert.doesNotMatch(render(Clients, { scopes: operator }), /<a |<button/)
    cache.setQueryData(["components"], { amnezia: { installed: false } })
    assert.doesNotMatch(render(Clients), /<a |<button/)
    cache.setQueryData(["components"], { amnezia: { installed: true } })
  })

  await t.test("missing core, read-only inventory and inventory failures still allow retry", () => {
    cache.setQueryData(["xray", "accounts"], [])
    for (const change of [{ coreState: "missing" }, { panelId: null }, { canCreate: false }, { problem: "xray-unavailable" }]) {
      cache.setQueryData(["xray", "interfaces", true], { ...panel, ...change })
      const html = render(XrayClients)
      assert.match(html, /Обновить/)
      assert.doesNotMatch(html, /Создать интерфейс|Добавить клиента|Выберите клиента|Клиентов нет/)
    }
  })

  await t.test("existing interfaces allow the first client without interface management rights", () => {
    cache.setQueryData(["clients"], [])
    cache.setQueryData(["components"], { amnezia: { installed: true } })
    cache.setQueryData(["xray", "accounts"], [])
    cache.setQueryData(["configs"], [configuration])
    inventory([inbound])
    inventory([inbound], false)
    const awg = render(Clients, { language: "en", scopes: operator })
    const xray = render(XrayClients, { language: "en", scopes: operator })
    assert.match(awg, /href="\/clients\/new\?config=21"[^>]*>.*Add AmneziaWG client/)
    assert.match(xray, /Add Xray client/)
    assert.doesNotMatch(awg + xray, /<select|Refresh| disabled=|Create .*interface/)
    assert.doesNotMatch(render(Clients, { scopes: reader }), /<a |<button/)
  })

  await t.test("returning from Xray creation uses the exact binding and never falls back to another one", () => {
    const state = { clientInbound: "in-2" }
    cache.setQueryData(["xray", "accounts"], [])
    inventory([inbound])
    const missing = render(XrayClients, { state })
    assert.match(missing, /Обновить/)
    assert.doesNotMatch(missing, /role="dialog"|Добавить клиента Xray/)
    inventory([inbound, { ...inbound, id: "in-2", inboundId: 5, name: "Second" }])
    const html = render(XrayClients, { state })
    assert.match(html, /role="dialog"/)
    assert.match(html, /value="in-2" selected="">Second/)
    assert.doesNotMatch(html, /value="in-1" selected/)
    assert.doesNotMatch(render(XrayClients), /role="dialog"/)
  })

  await t.test("single selection and explicit choices survive an unavailable Xray inventory", () => {
    inventory([inbound])
    const one = { id: "one", name: "Office" }
    const two = { id: "two", name: "Home" }
    for (const account of [one, two]) {
      cache.setQueryData(["xray", "account", account.id], {
        ...account, configurations: [], policy: null, status: "active", subscriptionId: "", subscription: "",
      })
    }
    cache.setQueryData(["xray", "accounts"], [one])
    const single = render(XrayClients)
    assert.match(single, />Office<\/h2>/)
    assert.doesNotMatch(single, /id="xray-account"/)
    const explicit = render(XrayClients, { search: "?id=two" })
    assert.match(explicit, />Home<\/h2>/)
    assert.doesNotMatch(explicit, />Office<\/h2>/)
    cache.setQueryData(["xray", "accounts"], [one, two])
    const multiple = render(XrayClients)
    assert.match(multiple, /id="xray-account"/)
    assert.match(multiple, /Добавить клиента Xray/)
    assert.match(multiple, /Обновить/)
    cache.setQueryData(["xray", "interfaces", true], { ...panel, problem: "xray-unavailable" })
    const selected = render(XrayClients, { search: "?id=two" })
    assert.match(selected, />Home<\/h2>/)
    assert.match(selected, /Обновить/)
    assert.doesNotMatch(selected, /Создать интерфейс|Добавить клиента|>Office<\/h2>/)
  })

  await t.test("one AmneziaWG client shows details without a bulk selection, filters keep their controls", () => {
    const one = { id: 3, name: "Desk", templateId: null, configId: 21, config: "Local", address: [], note: "",
      state: { isOnline: false, cut: [], txRate: 0, rxRate: 0 }, dailyLimit: 0 }
    cache.setQueryData(["configs"], [configuration])
    cache.setQueryData(["components"], { amnezia: { installed: true } })
    cache.setQueryData(["clients"], [one])
    cache.setQueryData(["client-info", 3, 30], {
      ...one, connection: { cut: [], reason: null }, configuration: null, statistics: { canRead: false },
      traffic: { history: [] }, limits: { source: "none", status: null, legacyDailyLimit: 0 },
    })
    for (const matches of [true, false]) {
      window.matchMedia = () => ({ matches })
      const html = render(Clients)
      assert.match(html, /data-testid="client-info"/)
      assert.doesNotMatch(html, /type="checkbox"[^>]* checked=""/)
      const filtered = render(Clients, { search: "?find=absent" })
      assert.match(filtered, /id="client-config"/)
      assert.doesNotMatch(filtered, /data-testid="client-info"|Создать интерфейс/)
    }
    cache.setQueryData(["clients"], [one, { ...one, id: 4, name: "Travel" }])
    cache.setQueryData(["configs"], [configuration, { ...configuration, id: 33 }])
    const html = render(Clients, { search: "?config=21" })
    assert.match(html, /href="\/clients\/new\?config=21"/)
    assert.match(html, /Travel/)
    assert.match(html, /Обновить/)
    assert.doesNotMatch(html, /data-testid="client-info"/)
  })
})
