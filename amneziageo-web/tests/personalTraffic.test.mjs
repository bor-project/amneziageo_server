import test from "node:test"
import assert from "node:assert/strict"
import { fileURLToPath } from "node:url"
import { createElement as element } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import { Provider } from "react-redux"
import { configureStore } from "@reduxjs/toolkit"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import { createServer } from "vite"
import { canWrite, historyRange, targetTotals, trafficGroups, utcDay } from "../src/components/personalTraffic.ts"

const gib = 1024 ** 3
const base = {
  editable: true, stamp: "v1", limits: null, usedBytes: 0, remainingBytes: null,
  error: "", updatedUtc: "2026-12-28T15:00:00Z",
}
const owner = {
  ...base, scope: "owner", id: "c", name: "Alex", downloadBytes: 4 * gib, uploadBytes: 2 * gib,
  limits: {
    enabled: true, uploadBitsPerSecond: 1000000, downloadBitsPerSecond: 60000000, quotaBytes: 10 * gib,
    period: "month", quotaAction: "block", exceededUploadBitsPerSecond: 0, exceededDownloadBitsPerSecond: 0,
  },
  usedBytes: 7 * gib, remainingBytes: 3 * gib,
}
const laptop = { ...base, scope: "device", id: "l", name: "Laptop", downloadBytes: 4 * gib, uploadBytes: gib }
const phone = { ...laptop, id: "p", name: "Phone", downloadBytes: 0 }
const first = {
  ...base, scope: "profile", id: "awg1", name: "Office", deviceId: "l", serverId: "s1", protocol: "awg", interfaceId: "1",
  downloadBytes: 2 * gib, uploadBytes: gib,
}
const second = { ...first, protocol: "xray", id: "x1", name: "Home", uploadBytes: 0 }
const third = { ...second, deviceId: "p", id: "x2", uploadBytes: gib, downloadBytes: 0 }
const rows = [owner, first, laptop, second, phone, third]

test("UTC dates include both boundaries, start weeks on Monday and cover leap days", () => {
  const today = utcDay(new Date("2026-01-05T00:30:00+02:00"))
  assert.equal(today, "2026-01-04")
  assert.deepEqual(historyRange("day", today), { from: today, to: today })
  assert.deepEqual(historyRange("week", today), { from: "2025-12-29", to: today })
  assert.deepEqual(historyRange("month", today), { from: "2026-01-01", to: today })
  assert.deepEqual(historyRange("all", today), {})
  const leap = "2024-02-29"
  assert.deepEqual(historyRange("custom", today, leap, leap), { from: leap, to: leap })
  for (const [from, to] of [["", today], [today, ""], ["2025-02-29", today], [today, leap], ["bad", "bad"]]) {
    assert.equal(historyRange("custom", today, from, to), null)
  }
})

test("device and assignment grouping use the same three profiles once, regardless of row order", () => {
  const devices = trafficGroups(rows, "devices")
  assert.deepEqual(devices.map((group) => group.device), [laptop, phone])
  assert.deepEqual(devices.map((group) => group.profiles), [[first, second], [third]])
  const groups = trafficGroups(rows, "targets")
  assert.deepEqual(groups.map((group) => group.profiles), [[first], [second, third]])
  assert.deepEqual(groups.map((group) => targetTotals(group.profiles)), [
    { downloadBytes: 2 * gib, uploadBytes: gib, missing: false },
    { downloadBytes: 2 * gib, uploadBytes: gib, missing: false },
  ])
  assert.equal(groups.flatMap((group) => group.profiles)
    .reduce((sum, profile) => sum + profile.downloadBytes + profile.uploadBytes, 0), 6 * gib)
})

test("retired profiles and distinct servers keep separate identities even with equal names", () => {
  const remote = { ...second, serverId: "s2", id: "x3" }
  const retired = { ...first, id: "gone", deviceId: "old", interfaceId: null, editable: false }
  const empty = { ...phone, id: "new", name: "Phone" }
  const history = rows.concat([remote, retired, empty])
  assert.equal(trafficGroups(history, "targets").length, 4)
  const devices = trafficGroups(history, "devices")
  assert.equal(devices.length, 4)
  assert.deepEqual(devices.find((row) => row.key === "old").profiles, [retired])
  assert.equal(devices.find((row) => row.key === "new").profiles.length, 0)
})

test("an editor tolerates traffic changes but rejects an outdated policy and access changes", () => {
  assert.equal(canWrite(laptop, { ...laptop, uploadBytes: 123 }), true)
  for (const current of [undefined, { ...laptop, editable: false }, { ...laptop, stamp: "v2" },
    { ...laptop, scope: "owner" }, phone]) assert.equal(canWrite(laptop, current), false)
})

test("personal traffic uses the live components and REST client", async (t) => {
  const vite = await createServer({
    root: fileURLToPath(new URL("../", import.meta.url)),
    server: { middlewareMode: true, hmr: false, ws: false, watch: null },
    optimizeDeps: { noDiscovery: true },
  })
  const cache = new QueryClient()
  try {
    globalThis.document = { baseURI: "http://localhost/" }
    globalThis.window = { location: new URL(document.baseURI), matchMedia: () => ({ matches: false }) }
    const { TrafficBreakdown } = await vite.ssrLoadModule("/src/components/OwnerTraffic.tsx")
    const { LimitsDialog } = await vite.ssrLoadModule("/src/components/PersonalTrafficLimits.tsx")
    const { useTrafficWrite, usePersonalTraffic } = await vite.ssrLoadModule("/src/api/personalTraffic.ts")
    const { client } = await vite.ssrLoadModule("/src/api/client.ts")

    function render(language, view) {
      const store = configureStore({ reducer: () => ({ ui: { language } }) })
      return renderToStaticMarkup(element(Provider, { store }, element(QueryClientProvider, { client: cache }, view)))
    }

    await t.test("Russian device totals display history separately from quota and both speed directions", () => {
      const html = render("ru", element(TrafficBreakdown, { rows, interfaces: [], grouping: "devices", edit() {} }))
      for (const word of ["6.00 ГБ", "5.00 ГБ", "Текущая квота", "7.00 ГБ из 10.00 ГБ", "Осталось · 3.00 ГБ",
        "К клиенту, Мбит/с · 60", "От клиента, Мбит/с · 1", "Laptop", "Phone", "Обновлено"]) assert.ok(html.includes(word), word)
      assert.equal(html.match(/<button /g).length, 7)
      assert.equal(html.match(/<time /g).length, 6)
    })

    await t.test("assignment rollups are read-only and viewer mode offers no writes", () => {
      const props = { rows, interfaces: [{ ...second, name: "Europe", server: "North" }], grouping: "targets" }
      const html = render("en", element(TrafficBreakdown, props))
      for (const word of ["Europe", "North", "Laptop", "Phone", "3.00 GB", "6.00 GB", "Current quota"]) assert.ok(html.includes(word))
      assert.ok(!html.includes("<button"))
      const edit = render("en", element(TrafficBreakdown, { ...props, edit() {} }))
      assert.equal(edit.match(/<button /g).length, 5)
    })

    await t.test("legacy Xray account totals stay outside profile sums and quota controls", () => {
      const legacyXray = [{ name: "Shared", uploadBytes: 12 * gib, downloadBytes: 5 * gib }]
      for (const grouping of ["devices", "targets"]) {
        const html = render("en", element(TrafficBreakdown, { rows, legacyXray, interfaces: [], grouping, edit() {} }))
        assert.ok(html.includes("Shared") && html.includes("17.00 GB"))
        assert.ok(html.includes("6.00 GB") && !html.includes("23.00 GB"))
        assert.ok(!html.slice(html.indexOf("Shared")).includes("<button"))
      }
    })

    await t.test("missing data differs from zero and failed application is visible", () => {
      const stale = { ...first, updatedUtc: null, editable: false, downloadBytes: 0, uploadBytes: 0, error: "unavailable" }
      const missing = render("ru", element(TrafficBreakdown, { rows: [stale], interfaces: [], grouping: "targets", edit() {} }))
      assert.ok(missing.includes("Нет данных") && missing.includes("Нет свежих данных"))
      assert.ok(!missing.includes("<button") && !missing.includes("0 Б"))
      const zero = { ...stale, error: "apply", updatedUtc: first.updatedUtc }
      const html = render("ru", element(TrafficBreakdown, { rows: [zero], interfaces: [], grouping: "devices" }))
      assert.ok(html.includes("не применил лимиты") && html.includes("0 Б"))
    })

    await t.test("a stale editor keeps the original values and prevents saving", () => {
      const draft = { action: "save", row: owner, label: owner.name }
      const current = { ...owner, stamp: "v2", limits: null }
      const html = render("en", element(LimitsDialog, { ownerId: owner.id, draft, current, close() {} }))
      assert.ok(html.includes("Settings changed") && html.includes('value="60"') && html.includes('value="10"'))
      assert.match(html, /disabled=""[^>]*>Save<\/button>/)
    })

    await t.test("GET forwards date bounds, saving and resetting send only the selected scope and stamp", async () => {
      const calls = []
      client.defaults.adapter = async (config) => {
        calls.push({ path: config.url, method: config.method, params: config.params,
          body: config.data && JSON.parse(config.data) })
        return { data: { rows }, status: 200, statusText: "OK", headers: {}, config }
      }
      const period = { from: "2026-12-01", to: "2026-12-28" }
      let request, write
      function Consumer() {
        request = usePersonalTraffic(owner.id, period)
        write = useTrafficWrite(owner.id)
        return null
      }
      render("en", element(Consumer))
      assert.deepEqual((await request.refetch()).data, { rows })
      await write.mutateAsync({ action: "save", row: first, limits: owner.limits })
      await write.mutateAsync({ action: "reset", row: owner })
      const path = "/personal/c/traffic"
      assert.deepEqual(calls, [
        { path, method: "get", params: period, body: undefined },
        { path, method: "put", params: undefined, body: { scope: "profile", id: first.id, stamp: first.stamp, limits: owner.limits } },
        { path: path + "/reset", method: "post", params: undefined, body: { scope: "owner", id: owner.id, stamp: owner.stamp } },
      ])
    })
  } finally {
    cache.clear()
    delete globalThis.window
    delete globalThis.document
    await vite.close()
  }
})
