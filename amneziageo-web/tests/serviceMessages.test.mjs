import test from "node:test"
import assert from "node:assert/strict"
import { registerHooks } from "node:module"
import { en } from "../src/i18n/en.ts"
import { ru } from "../src/i18n/ru.ts"

const hooks = registerHooks({
  resolve(id, context, next) {
    if (id.startsWith("@/")) return next(new URL("../src/" + id.slice(2) + ".ts", import.meta.url).href, context)
    return next(id === "./tokens" || id === "./client" ? id + ".ts" : id, context)
  },
})
globalThis.document = { baseURI: "https://panel.example/" }
const { firewallNotice, firewallCheck } = await import("../src/components/firewallNotice.ts")
const { serviceIssue, serviceReference } = await import("../src/components/serviceIssue.ts")
delete globalThis.document
hooks.deregister()

const check = { kind: "forward", interface: "awg0", source: "fd63:118::/64", destination: "eth0", port: 0, protocol: "", state: "no-user-allow" }
const legacy = { code: "ufw-forward-missing-allow", detail: "awg0 → eth0, fd63:118::/64" }
const translate = (words) => (key, values) => words[key].replace(/\{(\w+)\}/g, (_, name) => values[name])

test("UFW checks describe potential impact separately from the verified rule and next steps", () => {
  for (const words of [ru, en]) {
    const t = translate(words)
    assert.deepEqual(firewallCheck(legacy), check)
    const current = firewallCheck({ ...legacy, firewall: check, detail: "secret" })
    const { message, evidence, advice } = firewallNotice(t, current)
    assert.match(message, /может|may/)
    assert.match(message, /IPv6/)
    assert.doesNotMatch(message, /DROP|UFW|eth0|secret|awg0|fd63/)
    for (const term of ["UFW", "DROP", "awg0", "eth0", check.source]) assert.ok(evidence.includes(term))
    assert.match(advice, /VPN/)
    assert.doesNotMatch(evidence + advice, /secret/)
    const blocked = firewallNotice(t, { ...current, state: "closed" })
    assert.notEqual(blocked.message, message)
    assert.doesNotMatch(blocked.evidence, /DROP/)
  }
})

test("DNS diagnostics preserve protocol, family and endpoint for both formats", () => {
  for (const words of [ru, en]) {
    const t = translate(words)
    for (const protocol of ["udp", "tcp"]) {
      const row = { code: "ufw-dns-closed", detail: "awg1, 10.1.1.0/24 → 10.1.1.1, " + protocol + "/53" }
      const dns = firewallCheck(row)
      assert.deepEqual(firewallCheck({ ...row, firewall: dns }), dns)
      const { message, evidence, advice } = firewallNotice(t, dns)
      assert.match(message, /IPv4/)
      assert.doesNotMatch(message, /53|DROP|UFW/)
      for (const term of ["10.1.1.0/24", "10.1.1.1", "53", protocol.toUpperCase()]) assert.ok(evidence.includes(term))
      assert.match(advice, /DNS/)
    }
  }
})

test("malformed paths and unsupported server diagnostics do not leak raw details", () => {
  for (const change of [{ interface: "name?key=secret" }, { destination: "https://secret" },
    { destination: "--help" }, { interface: ".." },
    { source: "10.0.0.1/24/secret" }, { source: "10.0.0.1/35" }, { state: "open" }, { kind: "dns" }]) {
    assert.equal(firewallCheck({ ...legacy, firewall: { ...check, ...change } }), undefined)
  }
  assert.equal(firewallCheck({ ...legacy, detail: legacy.detail + "?secret" }), undefined)
  for (const words of [ru, en]) {
    const t = translate(words)
    for (const code of ["port-refused", "front-down", "certificate-name", "proxy-fault", "constructor", "secret"]) {
      const result = serviceIssue(t, "en", { code, detail: "https://host/?token=secret" })
      assert.ok(result.message && result.advice)
      assert.doesNotMatch(result.message + result.advice, /secret|undefined|\{.+\}/)
    }
    assert.equal(serviceReference({ kind: "proxy", name: "secret", proxyId: 7, ports: [] }, t), t("services.proxy", { name: "#7" }))
    assert.equal(serviceIssue(t, "ru", { code: "interface-down", detail: "no-module" }).advice, t("services.adminModule"))
  }
})
