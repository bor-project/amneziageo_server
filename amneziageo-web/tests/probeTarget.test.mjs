import assert from "node:assert/strict"
import test from "node:test"
import { parseProbe, probeLabel, probeValue, switchProbe } from "../src/components/probeTarget.ts"

test("probe targets preserve legacy DNS addresses and explicit ports", () => {
  for (const value of ["1.1.1.1", "1.1.1.1:53", "2001:db8::1", "[2001:db8::1]:5353"]) {
    assert.deepEqual(parseProbe(value), { type: "dns", target: value })
    assert.equal(probeValue("dns", value), value)
  }
})

test("pasting a probe URL uses its scheme once and preserves the path", () => {
  assert.equal(probeValue("dns", " HTTPS://192.0.2.1/Health"), "https://192.0.2.1/Health")
  assert.equal(probeValue("http", "http://192.0.2.1"), "http://192.0.2.1")
  assert.equal(probeValue("https", "192.0.2.1:443/path"), "https://192.0.2.1:443/path")
  assert.equal(switchProbe("http://[2001:db8::2]:80/health/path", "https"), "https://[2001:db8::2]:80/health/path")
})

test("switching to TCP or DNS drops the HTTP path and retains IPv6 brackets", () => {
  assert.equal(switchProbe("https://[2001:db8::2]:443/a/b", "tcp"), "tcp://[2001:db8::2]:443")
  assert.equal(switchProbe("2001:db8::2", "tcp"), "tcp://[2001:db8::2]")
  assert.equal(switchProbe("http://192.0.2.1:8080/a", "dns"), "192.0.2.1:8080")
})

test("only Xray TCP asks for a server greeting", () => {
  const t = (key) => key
  assert.equal(probeLabel("tcp", true, t), "outbounds.tcpGreeting")
  assert.equal(probeLabel("tcp", false, t), "TCP")
  for (const type of ["dns", "http", "https"]) {
    assert.equal(probeLabel(type, true, t), probeLabel(type, false, t))
  }
})
