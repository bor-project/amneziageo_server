import test from "node:test"
import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { createElement as element } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import { MemoryRouter } from "react-router-dom"
import { Provider } from "react-redux"
import { configureStore } from "@reduxjs/toolkit"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createServer } from "vite"
import { adoptionDraft, filterCandidates, groupCandidates, initialSelection } from "../src/components/adoption.ts"
import { deviceStatus, subscriptionTargets } from "../src/components/personal.ts"

const awg = { protocol: "awg", id: "1", clientId: "1", server: "North", interfaceId: "a", interfaceName: "wg0",
  name: "Shared name", conflict: null }
const xray = { ...awg, protocol: "xray", interfaceId: "x", interfaceName: "VLESS" }
const extra = { ...xray, id: "2", interfaceId: "y", interfaceName: "Trojan" }
const other = { ...xray, id: "3", clientId: "3" }
const device = { id: "phone", name: "Phone", bound: false, invitable: true, allowed: true, revoked: false,
  profiles: [{ ...awg, id: "personal", adopted: true, allowed: true, action: "keep", available: true, provisioned: true }],
  appliedRevision: 0, publishedRevision: 0 }
const owner = { id: "owner", name: "Owner", stamp: "v1", enabled: true, published: true, deviceLimit: 2,
  effective: [], included: [], excluded: [], devices: [device] }
const destination = { ownerId: owner.id, deviceId: device.id, ownerName: "unused", deviceName: "unused" }
const candidates = [awg, xray, extra, other]
const groups = groupCandidates(candidates)
const selected = new Set(["awg:1", "xray:1"])
const profiles = [{ protocol: "awg", id: "1" }, { protocol: "xray", id: "1" }, { protocol: "xray", id: "2" }]
const draft = { ownerId: owner.id, deviceId: device.id, profiles }

test("only explicit IDs select AWG and every inbound of the same Xray account", () => {
  assert.deepEqual(initialSelection(groups, [awg, extra]), { selected, missing: false })
  assert.equal(initialSelection(groups, [other, { ...awg, id: "missing" }]).missing, true)
  assert.deepEqual(filterCandidates(groups, "  trOjAN  ").flatMap((one) => one.profiles), [xray, extra])
  assert.deepEqual(adoptionDraft([owner], destination, groups, selected), draft)
})

test("creation uses names only for new records and never silently falls back to another destination", () => {
  const values = { ownerId: "new", deviceId: "new", ownerName: " Alex ", deviceName: " Home " }
  assert.deepEqual(adoptionDraft([], values, groups, selected), { ownerName: "Alex", deviceName: "Home", profiles })
  assert.deepEqual(adoptionDraft([owner], { ...values, ownerId: owner.id }, groups, selected),
    { ownerId: owner.id, deviceName: "Home", profiles })
  for (const change of [{ ownerName: " " }, { deviceName: "" }, { deviceId: device.id }, { ownerId: "missing" }]) {
    assert.equal(adoptionDraft([owner], { ...values, ...change }, groups, selected), null)
  }
  for (const current of [{ ...owner, enabled: false }, { ...owner, devices: [] },
    { ...owner, devices: [{ ...device, revoked: true }] }, { ...owner, devices: [{ ...device, allowed: false }] }]) {
    assert.equal(adoptionDraft([current], destination, groups, selected), null)
  }
})

test("a single conflicting inbound prevents approval of the entire selection", () => {
  for (const conflict of ["shared", "external", "occupied", "credentials", "unavailable"]) {
    const choices = groupCandidates([awg, xray, { ...extra, conflict }])
    assert.equal(choices[1].conflict, conflict)
    assert.equal(adoptionDraft([owner], destination, choices, selected), null)
  }
  assert.equal(adoptionDraft([owner], destination, groups, new Set()), null)
  assert.equal(adoptionDraft([owner], destination, groups, new Set(["awg:1", "missing"])), null)
})

test("unbound devices and manually adopted targets are distinct from approval and template state", () => {
  assert.equal(deviceStatus(device), "unbound")
  assert.equal(deviceStatus({ ...device, allowed: false }), "requested")
  assert.equal(deviceStatus({ ...device, revoked: true }), "revoked")
  assert.deepEqual(subscriptionTargets(owner), device.profiles)
  assert.equal(subscriptionTargets({ ...owner, effective: [awg] }).length, 1)
  assert.equal(owner.effective.length, 0)
})

test("device management, assignment and credential-free preview use the server contract", async (t) => {
  const vite = await createServer({
    root: fileURLToPath(new URL("../", import.meta.url)),
    server: { middlewareMode: true, hmr: false, ws: false, watch: null },
    optimizeDeps: { noDiscovery: true },
  })
  const cache = new QueryClient()
  try {
    globalThis.document = { baseURI: "http://localhost/" }
    globalThis.window = { location: new URL(document.baseURI), matchMedia: () => ({ matches: false }) }
    const { OwnerDetails } = await vite.ssrLoadModule("/src/components/OwnerDetails.tsx")
    const { PersonalTargets } = await vite.ssrLoadModule("/src/components/PersonalTargets.tsx")
    const { PersonalNameDialog } = await vite.ssrLoadModule("/src/components/PersonalNameDialog.tsx")
    const { AdoptionDialog, AssignmentImpact } = await vite.ssrLoadModule("/src/components/AdoptionDialog.tsx")
    const { useSaveName, copyInvitation } = await vite.ssrLoadModule("/src/api/personal.ts")
    const { useCandidates, useAdoptionPreview, useApplyAdoption } = await vite.ssrLoadModule("/src/api/personalAdoption.ts")
    const { client } = await vite.ssrLoadModule("/src/api/client.ts")
    const data = { templates: [], interfaces: [], owners: [owner] }

    function render(language, view) {
      const store = configureStore({ reducer: () => ({
        ui: { language }, auth: { user: { scopes: ["clients:write"] } }, spots: { query: {} },
      }) })
      return renderToStaticMarkup(element(Provider, { store }, element(QueryClientProvider, { client: cache },
        element(MemoryRouter, null, view))))
    }

    await t.test("only an eligible device and administrator see the link action, never an owner-wide link", () => {
      const view = (current, may, page = "devices") => render("ru", element(OwnerDetails, { owner: current, data, may, view: page }))
      const html = view(owner, true)
      for (const text of ["Ожидает привязки", "Добавить устройство", "Назначить устройству", "Скопировать ссылку",
        "Переименовать конфигурацию", "Shared name", "Назначено вручную"]) assert.ok(html.includes(text), text)
      assert.doesNotMatch(view(owner, false), /Переименовать|Скопировать ссылку|Добавить устройство|Назначить устройству/)
      const subscription = view(owner, true, "subscription")
      assert.ok(subscription.includes("Назначено устройствам") && subscription.includes("Shared name"))
      assert.doesNotMatch(subscription, /Скопировать ссылку|Нет конфигураций/)
      for (const current of [{ ...owner, enabled: false }, { ...owner, published: false },
        { ...owner, devices: [{ ...device, revoked: true }] }, { ...owner, devices: [{ ...device, invitable: false }] }]) {
        assert.doesNotMatch(view(current, true), /Скопировать ссылку/)
      }
    })

    await t.test("existing owners with assigned profiles can open priorities and add permitted backups", () => {
      const current = { ...owner, devices: [{ ...device, profiles: [{ ...device.profiles[0], priority: 1 }] }] }
      const details = (view, may) => render("ru", element(OwnerDetails, { owner: current, view, data, may }))
      assert.match(details("owner", true), /href="\/clients\/personal\/owner\/edit"[^>]*>[^]*Конфигурации и приоритеты/)
      assert.doesNotMatch(details("owner", false), /\/owner\/edit/)
      assert.match(details("devices", false), /Резервный 1/)
      assert.match(details("subscription", false), /Резервный 1/)
      const target = { ...awg, serverId: "A", available: true, local: true, priority: 0 }
      const next = { ...xray, serverId: "B", name: "Outside", available: true, local: false }
      const manual = { ...target, interfaceId: "old", priority: 1 }
      const props = { interfaces: [target, manual, next], original: [target], selection: [target],
        assigned: [{ profile: manual, device }], manual: [manual] }
      const html = render("ru", element(PersonalTargets, props))
      assert.match(html, /Назначено устройствам/)
      assert.match(html, /Phone/)
      assert.match(html, /value="1" selected="">Резервный 1/)
      assert.match(html, /value="0" selected="">Основной/)
      assert.equal(html.match(/>Добавить в резерв</g)?.length, 1)
      assert.match(render("en", element(PersonalTargets, props)), /Add as backup/)
      assert.doesNotMatch(render("en", element(PersonalTargets, { ...props, readOnly: true })), /Add as backup/)
    })

    await t.test("an offline primary can yield its rank while new offline assignments stay blocked", () => {
      const main = { ...awg, serverId: "A", available: false, local: false, priority: 0 }
      const backup = { ...xray, serverId: "B", available: true, local: true, priority: 1 }
      const offline = { ...main, interfaceId: "unassigned" }
      const props = { interfaces: [main, backup, offline], original: [main, backup], selection: [main, backup] }
      const html = render("ru", element(PersonalTargets, props))
      assert.equal(html.match(/<select /g)?.length, 2)
      assert.doesNotMatch(html, /<(?:select|option) [^>]* disabled=""/)
      assert.match(html, /<input type="checkbox"[^>]* disabled=""/)
      assert.doesNotMatch(html, /Добавить в резерв/)
    })

    await t.test("a stale rename remains visible with disabled submission", () => {
      const target = { kind: "device", ownerId: owner.id, deviceId: device.id, stamp: owner.stamp, name: "Phone" }
      const html = render("en", element(PersonalNameDialog, { target, stale: true, close() {} }))
      assert.ok(html.includes("Settings have changed") && html.includes('value="Phone"'))
      assert.match(html, /disabled=""[^>]*>Save<\/button>/)
    })

    await t.test("the dialog preselects the whole Xray account and identifies shared links", () => {
      cache.setQueryData(["personal"], data)
      cache.setQueryData(["personal", "adoption"], [awg, xray, extra, { ...other, conflict: "shared" }])
      const html = render("en", element(AdoptionDialog, { ...destination, initial: [extra], close() {} }))
      assert.ok(html.includes("Selected 2 of 4") && html.includes("Other clients use this link"))
      assert.equal(html.match(/type="checkbox"/g).length, 3)
      assert.equal(html.match(/checked=""/g).length, 1)
    })

    const plan = { confirmation: "hidden-review-value", ownerName: owner.name, deviceName: device.name,
      profiles: [{ ...awg, access: "active", linkEffect: "replaced", history: "preserved" },
        { ...xray, access: "disabled", linkEffect: "none", history: "aggregate" }],
      restartXray: false,
      automatic: [{ protocol: "awg", server: "East", interfaceName: "wg2" }],
    }

    await t.test("the impact lists profiles, access, links, history and template additions without the confirmation", () => {
      const html = render("ru", element(AssignmentImpact, { draft, plan }))
      for (const text of ["Owner", "Phone", "North", "VLESS", "Доступ отключён", "Прежнюю ссылку", "История расхода",
        "учётной записи Xray", "Дополнительно при привязке", "East", "wg2"]) assert.ok(html.includes(text), text)
      assert.ok(!html.includes(plan.confirmation))
      assert.ok(!html.includes("Перезапуск Xray"))
    })

    await t.test("the impact shows a single Xray restart only when the server requires one", () => {
      const restarting = { ...plan, restartXray: true }
      const ru = render("ru", element(AssignmentImpact, { draft, plan: restarting }))
      const en = render("en", element(AssignmentImpact, { draft, plan: restarting }))
      assert.equal(ru.match(/Перезапуск Xray · активные подключения прервутся/g)?.length, 1)
      assert.equal(en.match(/Xray restart · active connections will be interrupted/g)?.length, 1)
      assert.ok(!render("en", element(AssignmentImpact, { draft, plan })).includes("Xray restart"))
    })

    await t.test("only the chosen identifiers, typed names and revision reach each endpoint", async () => {
      const calls = []
      const devicePath = "/personal/owner/devices"
      const adoptionPath = "/personal/adoption"
      let copied
      Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: (value) => { copied = value } } })
      client.defaults.adapter = async (config) => {
        calls.push([config.method, config.url, config.data && JSON.parse(config.data)])
        const data = config.url.endsWith("/invitation") ? { url: "test-link" }
          : config.url.endsWith("/preview") ? plan : config.method === "get" ? { candidates } : {}
        return { data, status: 200, statusText: "OK", headers: {}, config }
      }
      let save, request, preview, apply
      function Consumer() {
        save = useSaveName()
        request = useCandidates()
        preview = useAdoptionPreview(draft)
        apply = useApplyAdoption()
        return null
      }
      render("en", element(Consumer))
      const ownerTarget = { ownerId: owner.id, stamp: owner.stamp }
      const deviceTarget = { ...ownerTarget, deviceId: device.id, name: device.name }
      const name = "Office"
      const value = { name, stamp: owner.stamp }
      for (const target of [{ ...ownerTarget, kind: "new" }, { ...deviceTarget, kind: "device" },
        { ...deviceTarget, kind: "profile", profileId: "profile" }, { kind: "xray", id: "x", name: "Old" }]) {
        await save.mutateAsync({ target, name })
      }
      assert.equal(await copyInvitation(owner.id, device.id, new AbortController().signal), true)
      assert.equal(copied, "test-link")
      assert.deepEqual((await request.refetch()).data, candidates)
      assert.deepEqual((await preview.refetch()).data, plan)
      await apply.mutateAsync({ draft, confirmation: plan.confirmation })
      assert.deepEqual(calls, [
        ["post", devicePath, value],
        ["put", devicePath + "/phone", value],
        ["put", devicePath + "/phone/profiles/profile", value],
        ["put", "/interfaces/xray/configurations/x/name", { name, previousName: "Old" }],
        ["post", devicePath + "/phone/invitation", null],
        ["get", adoptionPath, undefined],
        ["post", adoptionPath + "/preview", draft],
        ["post", adoptionPath + "/apply", { ...draft, confirmation: plan.confirmation }],
      ])
    })
  } finally {
    cache.clear()
    delete navigator.clipboard
    delete globalThis.window
    delete globalThis.document
    await vite.close()
  }
})
