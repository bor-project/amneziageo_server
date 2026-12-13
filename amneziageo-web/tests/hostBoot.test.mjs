import test from "node:test"
import assert from "node:assert/strict"
import { bootIssue, bootNotice, bootStep, repairAvailable, samePlan } from "../src/components/hostBootView.ts"
import { en } from "../src/i18n/en.ts"
import { ru } from "../src/i18n/ru.ts"

const report = {
  state: "bootRisk", current: "7.0.0-43-generic", next: "7.0.0-44-generic", target: "7.0.0-44-generic",
  reasons: ["missingInitrd"], canRepair: true, plan: ["rebuildInitrd", "updateGrub", "recheck"],
}
test("startup risks, module issues and the preserved working kernel have separate warnings", () => {
  for (const language of [en, ru]) {
    const t = (key) => language[key]
    const boot = bootNotice(report)
    assert.match(t(boot.heading), /файлов|Files/)
    assert.equal(bootNotice({ ...report, reasons: ["corruptInitrd"] }).heading, "hostBoot.bootRisk")
    assert.match(t(boot.impact), /SSH/)
    assert.match(t(boot.impact), /Не перезагружайте|Do not reboot/)
    assert.equal(boot.advice, undefined)
    assert.match(bootIssue(t, "missingInitrd"), /initrd/)
    const vpn = bootNotice({ ...report, state: "vpnRisk", reasons: ["missingModule"] })
    assert.match(t(vpn.heading), /AmneziaWG/)
    assert.doesNotMatch(t(vpn.impact), /SSH/)
    assert.match(t(vpn.impact), /VPN/)
    assert.match(t(vpn.advice), /может быть несовместима|may be incompatible/)
    assert.match(t(vpn.advice), /Перед обновлением ОС обновите AmneziaGeo|Update AmneziaGeo .* before upgrading the OS/)
    const fallback = bootNotice({ ...report, next: report.current, reasons: ["missingInitrd", "fallback"] })
    assert.equal(fallback.heading, "hostBoot.fallback")
    assert.doesNotMatch(t(fallback.impact), /SSH/)
    assert.equal(fallback.advice, undefined)
    assert.ok(t("hostBoot.technical"))
    assert.match(bootIssue(t, "container"), /container|контейнер/)
    assert.equal(bootIssue(t, "newReason"), t("hostBoot.issue.unknown"))
    assert.equal(bootStep(t, "newStep"), t("hostBoot.repairing"))
  }
})

test("a failed module and a boot problem retain both the impact and the upgrade order", () => {
  for (const module of ["missingModule", "dkmsFailed"]) {
    const reasons = ["missingInitrd", module, "dpkgPending"]
    const problem = bootNotice({ ...report, reasons })
    assert.equal(problem.impact, "hostBoot.bootImpact")
    assert.equal(problem.advice, "hostBoot.compatibility")
    const fallback = bootNotice({ ...report, reasons: [...reasons, "fallback"], next: report.current })
    assert.equal(fallback.impact, "hostBoot.fallbackImpact")
    assert.equal(fallback.advice, "hostBoot.compatibility")
  }
})

test("transient, unverified and healthy states do not report an incompatibility", () => {
  for (const state of ["updating", "repairing", "ready", "unknown", "unavailable"]) {
    assert.deepEqual(bootNotice({ ...report, state, reasons: ["dkmsFailed"] }), { heading: `hostBoot.${state}` })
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
