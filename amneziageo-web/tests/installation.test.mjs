import test from "node:test"
import assert from "node:assert/strict"
import { registerHooks } from "node:module"

const hooks = registerHooks({
  resolve(specifier, context, next) {
    return next(specifier === "@/api/scopes" ? new URL("../src/api/scopes.ts", import.meta.url).href : specifier, context)
  },
})
const { applicable, here, sections, settings } = await import("../src/components/menu.ts")
hooks.deregister()

const roles = ["amnezia", "updates", "subscriptions", "proxy"]

test("only installed roles appear in the sidebar and settings across all 16 installations", () => {
  for (let mask = 0; mask < 16; ++mask) {
    const installed = (role) => Boolean(mask & (1 << roles.indexOf(role)))
    const visible = (list) => list.filter((item) => applicable(item.needs, { installed, embedded: installed }))
      .map((item) => item.to)
    assert.deepEqual(visible(sections), [
      "/",
      ...installed("amnezia") ? ["/interfaces", "/clients", "/routing"] : [],
      ...installed("updates") ? ["/updates"] : [],
      ...installed("subscriptions") ? ["/subscriptions"] : [],
      ...installed("proxy") ? ["/proxies"] : [],
      "/settings",
    ])
    const pages = visible(settings)
    assert.ok(pages.includes("/settings/servers"))
    assert.ok(pages.includes("/settings/diagnostics"))
    assert.equal(pages.includes("/settings/geo"), installed("amnezia"))
    assert.equal(pages.includes("/settings/names"), installed("amnezia") || installed("proxy"))
    assert.ok(!pages.includes("/settings/services"))
    assert.ok(!pages.some((path) => path.startsWith("/settings/components")))
  }
})

test("standalone proxy keeps its section without exposing local templates or VPN pages", () => {
  const installation = { installed: (role) => role === "proxy", embedded: () => false }
  assert.equal(applicable(here(sections, "/proxies").needs, installation), true)
  assert.equal(applicable(here(settings, "/settings/names").needs, installation), false)
  assert.equal(applicable(here(settings, "/settings/geo/1/edit").needs, installation), false)
  assert.equal(applicable(here(sections, "/routing/dns").needs, installation), false)
})
