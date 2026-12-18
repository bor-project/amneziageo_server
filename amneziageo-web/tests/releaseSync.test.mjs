import assert from "node:assert/strict"
import test from "node:test"
import { defaultRepository, githubChange, releaseSyncState, repositoryUrl, syncAdvice } from "../src/components/releaseSyncState.ts"

const last = {
  downloaded: 2, skipped: 3, conflicts: 1, failed: 1,
  conflictIds: ["windows.exe"], failedIds: ["linux.deb"],
}
const initial = { available: true, github: [], canRestore: false, automatic: false, sources: ["alpha", "beta", "alpha"], running: false, last }

test("only allowed sources appear once and sync results retain conflicts and failed files", () => {
  const view = releaseSyncState(initial, undefined, false)
  assert.deepEqual(view.sources, ["alpha", "beta"])
  assert.equal(view.mayRun, true)
  assert.equal(view.mayChange, true)
  assert.deepEqual(view.last, last)
})

test("manual and scheduled sync both lock the controls and hide stale results", () => {
  for (const [status, pending] of [[initial, "run"], [{ ...initial, running: true }, undefined]]) {
    const view = releaseSyncState(status, pending, false)
    assert.equal(view.running, true)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, false)
    assert.equal(view.last, null)
  }
})

test("a missing source prevents a download but never prevents switching off automation", () => {
  for (const automatic of [false, true]) {
    const view = releaseSyncState({ ...initial, sources: [], automatic }, undefined, false)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, automatic)
  }
})

test("a pending preference or unsaved service settings block both actions", () => {
  for (const [pending, locked] of [[{ automatic: false }, false], [undefined, true]]) {
    const view = releaseSyncState(initial, pending, locked)
    assert.equal(view.mayRun, false)
    assert.equal(view.mayChange, false)
    assert.equal(view.saving, !!pending)
    assert.deepEqual(view.last, last)
  }
})

const official = { url: defaultRepository, stable: true, beta: false }
const custom = { url: "https://github.com/acme/releases", stable: false, beta: true }
const standalone = { ...initial, sources: [], github: [official], automatic: true }

test("a GitHub source alone permits a manual sync and a change of schedule", () => {
  const view = releaseSyncState(standalone, undefined, false)
  assert.equal(view.mayRun, true)
  assert.equal(view.mayChange, true)
  assert.equal(view.mayConfigure, true)
  assert.deepEqual(view.sources, [])
})

test("an inactive update server allows defaults but cannot synchronize", () => {
  const status = { ...standalone, available: false }
  const view = releaseSyncState(status, undefined, false)
  assert.equal(view.mayConfigure, true)
  assert.equal(view.mayRun, false)
  assert.equal(view.mayChange, false)
  for (const action of ["defaults", "restore", { github: [custom], automatic: false }]) {
    const pending = releaseSyncState(status, action, false)
    assert.equal(pending.mayConfigure, false)
    assert.equal(pending.saving, true)
  }
  assert.equal(releaseSyncState(status, undefined, true).mayConfigure, false)
})

test("repository links must not include credentials, redirects or arbitrary URL components", () => {
  assert.equal(repositoryUrl("  HTTPS://GitHub.com/Bor-project/AmneziaGeo.git/  "), defaultRepository)
  for (const url of [
    "http://github.com/org/client", "https://evil.github.com/org/client", "https://github.com@evil.com/org/client",
    "https://secret@github.com/org/client", "https://github.com:443/org/client", "https://github.com/o--rg/client",
    "https://github.com/-org/client", "https://github.com/org/..", "https://github.com/org/%2E",
    "https://github.com/org/repo.git.git", defaultRepository + "/releases", defaultRepository + "?token=secret",
    defaultRepository + "#secret", defaultRepository + "//", "javascript:alert(1)",
    "https://github.com/" + "a".repeat(40) + "/repo", "https://github.com/a/" + "b".repeat(101),
  ]) assert.equal(repositoryUrl(url), null)
})

test("sources are unique and have at least one channel", () => {
  const duplicate = { ...official, url: defaultRepository.toUpperCase() + ".git/" }
  assert.equal(githubChange(standalone, undefined, duplicate).error, "clientUpdates.repositoryDuplicate")
  assert.equal(githubChange(standalone, undefined, { ...custom, beta: false }).error, "clientUpdates.channelRequired")
  assert.equal(githubChange(initial, undefined, { ...custom, url: " " }).error, "clientUpdates.repositoryInvalid")
  const full = { ...standalone, github: Array.from({ length: 8 }, (_, i) => ({ ...custom, url: custom.url + i })) }
  assert.equal(githubChange(full, undefined, official).error, "clientUpdates.sourceLimit")
})

test("add, edit and remove preserve other sources and stop automation only for the last source", () => {
  const added = githubChange(standalone, undefined, { ...custom, url: custom.url + ".git" }).action
  assert.deepEqual(added, { github: [official, custom], automatic: true })
  const both = { ...standalone, ...added }
  const edited = { ...official, beta: true }
  assert.deepEqual(githubChange(both, official.url, edited).action, { github: [edited, custom], automatic: true })
  assert.equal(githubChange(both, official.url, custom).error, "clientUpdates.repositoryDuplicate")
  assert.deepEqual(githubChange(both, official.url).action, { github: [custom], automatic: true })
  assert.equal(githubChange(standalone, custom.url).error, "clientUpdates.sourceChanged")
  assert.deepEqual(githubChange(standalone, official.url).action, { github: [], automatic: false })
  assert.deepEqual(githubChange({ ...standalone, sources: ["alpha"] }, official.url).action, { github: [], automatic: true })
})

test("support details include configured repositories only, without credentials or URL parameters", () => {
  const name = "github.com/bor-project/amneziageo"
  const unsafe = "github.com/acme/releases?token=secret"
  const ids = [name, name, name + ":beta", name + ":unknown", unsafe, "github.com/other/project", "github.com/../something"]
  assert.equal(syncAdvice("check", ids, [], [official, { ...custom, url: "https://" + unsafe }]), "check\n" + name + "\n" + name + ":beta")
})
