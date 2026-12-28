import test from "node:test"
import assert from "node:assert/strict"
import { defaultSubscriptionName, fillProxyName, fillSubscriptionName, subscriptionNameKeys, unknownKeys } from "../src/components/names.ts"

const sample = { HOST: "sub.example", CLIENT: "Анна", ID: "aaaaaaaa-0000-4000-8000-000000000001" }

test("the subscription preview expands only public fields and matches the panel default", () => {
  assert.equal(defaultSubscriptionName, "{HOST}-{CLIENT}")
  assert.equal(fillSubscriptionName(" ", sample), "sub.example-Анна")
  assert.equal(fillSubscriptionName("{ client } | {id}", sample), "Анна | " + sample.ID)
  assert.deepEqual(unknownKeys("{HOST}-{TOKEN}-{ID}-{INTERFACE}", subscriptionNameKeys), ["{TOKEN}", "{INTERFACE}"])
  assert.equal(fillSubscriptionName("{HOST}-{CLIENT}", { ...sample, HOST: "" }), "Анна")
  assert.equal(fillSubscriptionName("{HOST}", { ...sample, HOST: "" }), "Анна")
})

test("truncated subscription and proxy previews keep complete UTF-16 characters", () => {
  const prefix = "A".repeat(127)
  assert.equal(fillSubscriptionName("{CLIENT}", { ...sample, CLIENT: prefix + "🌐" }), prefix)
  assert.equal(fillSubscriptionName("{CLIENT}", { ...sample, CLIENT: prefix + "ЯБ" }), prefix + "Я")
  assert.equal(fillProxyName("{PROXY}", { PROXY: "A".repeat(63) + "🌐" }, ""), "A".repeat(63))
})
