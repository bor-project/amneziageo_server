import type { BootPlan, HostBoot } from "@/api/hostBoot"
import type { Text, TextKey } from "@/i18n"

const steps: Record<string, TextKey> = {
  updateModule: "hostBoot.step.updateModule",
  configurePackages: "hostBoot.step.configurePackages",
  buildModule: "hostBoot.step.buildModule",
  rebuildInitrd: "hostBoot.step.rebuildInitrd",
  updateGrub: "hostBoot.step.updateGrub",
  recheck: "hostBoot.step.recheck",
}

const issues: Record<string, TextKey> = {
  noGrub: "hostBoot.issue.noGrub",
  unknownTarget: "hostBoot.issue.unknownTarget",
  missingKernel: "hostBoot.issue.missingKernel",
  missingInitrd: "hostBoot.issue.missingInitrd",
  unboundInitrd: "hostBoot.issue.unboundInitrd",
  corruptInitrd: "hostBoot.issue.corruptInitrd",
  missingDrivers: "hostBoot.issue.missingDrivers",
  uncheckedDrivers: "hostBoot.issue.uncheckedDrivers",
  dpkgPending: "hostBoot.issue.dpkgPending",
  missingModule: "hostBoot.issue.missingModule",
  dkmsFailed: "hostBoot.issue.dkmsFailed",
  diskFull: "hostBoot.issue.diskFull",
  noAccess: "hostBoot.issue.noAccess",
  unavailable: "hostBoot.issue.unavailable",
  aptBusy: "hostBoot.issue.aptBusy",
  invalidImage: "hostBoot.issue.invalidImage",
  container: "hostBoot.issue.container",
  missingTool: "hostBoot.issue.missingTool",
  checkFailed: "hostBoot.issue.checkFailed",
  timeout: "hostBoot.issue.timeout",
  repository: "hostBoot.issue.repository",
  noCandidate: "hostBoot.issue.noCandidate",
  configurePackages: "hostBoot.issue.configurePackages",
  buildModule: "hostBoot.issue.buildModule",
  rebuildInitrd: "hostBoot.issue.rebuildInitrd",
  updateGrub: "hostBoot.issue.updateGrub",
  repairFailed: "hostBoot.issue.repairFailed",
  planChanged: "hostBoot.issue.planChanged",
  busy: "hostBoot.issue.busy",
  missingHeaders: "hostBoot.issue.missingHeaders",
  unsupported: "hostBoot.issue.unsupported",
  held: "hostBoot.issue.held",
  failed: "hostBoot.issue.repairFailed",
}

interface BootNotice {
  heading: TextKey
  impact?: TextKey
  advice?: TextKey
}

export function bootNotice(report: HostBoot): BootNotice {
  if (report.state !== "bootRisk" && report.state !== "vpnRisk") {
    return { heading: `hostBoot.${report.state}` }
  }

  const moduleRisk = report.state === "vpnRisk" || report.reasons.some((code) => code === "missingModule" || code === "dkmsFailed")
  const advice = moduleRisk ? "hostBoot.compatibility" : undefined
  if (report.reasons.includes("fallback")) {
    return { heading: "hostBoot.fallback", impact: "hostBoot.fallbackImpact", advice }
  }
  if (report.state === "vpnRisk") {
    return { heading: "hostBoot.vpnRisk", impact: "hostBoot.vpnImpact", advice }
  }
  const missingFiles = report.reasons.includes("missingInitrd") || report.reasons.includes("missingKernel")
  return {
    heading: missingFiles ? "hostBoot.missingFiles" : "hostBoot.bootRisk",
    impact: "hostBoot.bootImpact",
    advice,
  }
}

export function bootIssue(t: Text, code: string): string {
  return Object.hasOwn(issues, code) ? t(issues[code]) : t("hostBoot.issue.unknown", { code })
}

export function bootStep(t: Text, code: string): string {
  return Object.hasOwn(steps, code) ? t(steps[code]) : t("hostBoot.repairing")
}

export function repairAvailable(report: HostBoot): boolean {
  return report.canRepair && (report.state === "bootRisk" || report.state === "vpnRisk") &&
    !!report.target && report.plan.length > 0 && report.plan.every((code) => Object.hasOwn(steps, code))
}

export function samePlan(reviewed: BootPlan, latest: BootPlan): boolean {
  return reviewed.target === latest.target && reviewed.plan.length === latest.plan.length &&
    reviewed.plan.every((step, index) => step === latest.plan[index])
}
