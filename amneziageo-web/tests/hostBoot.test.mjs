import test from "node:test"
import assert from "node:assert/strict"
import { bootHeading, bootIssue, bootStep, repairAvailable, samePlan } from "../src/components/hostBootView.ts"
import { en } from "../src/i18n/en.ts"
import { ru } from "../src/i18n/ru.ts"

const report = {
  state: "bootRisk", current: "7.0.0-43-generic", next: "7.0.0-44-generic", target: "7.0.0-44-generic",
  reasons: ["missingInitrd"], canRepair: true, plan: ["rebuildInitrd", "updateGrub", "recheck"],
}
test("startup risks, module issues and the preserved working kernel have separate warnings", () => {
  for (const language of [en, ru]) {
    const t = (key) => language[key]
    assert.match(t(bootHeading(report)), /SSH/)
    assert.match(bootIssue(t, "missingInitrd"), /initrd/)
    const vpn = t(bootHeading({ ...report, state: "vpnRisk", reasons: ["missingModule"] }))
    assert.doesNotMatch(vpn, /SSH/)
    assert.match(vpn, /VPN/)
    const fallback = bootHeading({ ...report, next: report.current, reasons: ["missingInitrd", "fallback"] })
    assert.equal(fallback, "hostBoot.fallback")
    assert.doesNotMatch(t(fallback), /SSH/)
    assert.match(bootIssue(t, "container"), /container|контейнер/)
    assert.equal(bootIssue(t, "newReason"), t("hostBoot.issue.unknown"))
    assert.equal(bootStep(t, "newStep"), t("hostBoot.repairing"))
  }
})

test("only a known repair plan with an actionable target can be reviewed", () => {
  assert.equal(repairAvailable(report), true)
  for (const invalid of [{ target: "" }, { canRepair: false }, { state: "updating" }, { state: "repairing" },
    { state: "unknown" }, { state: "ready" }, { state: "unavailable" }, { plan: [] }, { plan: ["unknown"] }]) {
    assert.equal(repairAvailable({ ...report, ...invalid }), false)
  }
})

test("confirmation is bound to the reviewed kernel and ordered steps", () => {
  const reviewed = { target: report.target, plan: [...report.plan] }
  assert.equal(samePlan(reviewed, report), true)
  assert.equal(samePlan(reviewed, { ...report, target: report.current }), false)
  assert.equal(samePlan(reviewed, { ...report, plan: [...report.plan].reverse() }), false)
  assert.equal(samePlan(reviewed, { ...report, plan: report.plan.slice(1) }), false)
})
