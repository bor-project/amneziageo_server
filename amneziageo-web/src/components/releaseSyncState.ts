import type { GitHubSource, SyncAction, SyncStatus } from "@/api/releaseSync"

export function releaseSyncState(status: SyncStatus, pending: SyncAction | undefined, locked: boolean) {
  const running = status.running || pending === "run"
  const saving = pending !== undefined && pending !== "run"
  const mayConfigure = !locked && !running && !saving
  const available = mayConfigure && status.available
  const sources = [...new Set(status.sources)]
  const mayRun = available && (sources.length > 0 || status.github.length > 0)
  return {
    sources,
    running,
    saving,
    mayConfigure,
    mayRun,
    mayChange: mayRun || (available && status.automatic),
    last: running ? null : status.last,
  }
}

export const defaultRepository = "https://github.com/bor-project/amneziageo"
export const maxRepositories = 8

export function repositoryUrl(value: string) {
  const match = /^https:\/\/github\.com\/([a-z0-9-]{1,39})\/([a-z0-9._-]{1,104})\/?$/i.exec(value.trim())
  if (!match || !/^[a-z0-9]+(?:-[a-z0-9]+)*$/i.test(match[1])) {
    return null
  }
  const repo = match[2].toLowerCase().replace(/\.git$/, "")
  return !repo || repo === "." || repo === ".." || repo.length > 100 || repo.endsWith(".git")
    ? null : `https://github.com/${match[1].toLowerCase()}/${repo}`
}

export function githubChange(status: SyncStatus, original?: string, draft?: GitHubSource) {
  const others = status.github.filter((source) => source.url !== original)
  if (original && others.length === status.github.length) {
    return { error: "clientUpdates.sourceChanged" } as const
  }
  if (!draft) {
    return { action: { automatic: status.automatic && (others.length > 0 || status.sources.length > 0), github: others } }
  }

  if (others.length >= maxRepositories) {
    return { error: "clientUpdates.sourceLimit" } as const
  }
  const url = repositoryUrl(draft.url)
  if (!url) {
    return { error: "clientUpdates.repositoryInvalid" } as const
  }
  if (others.some((item) => repositoryUrl(item.url) === url)) {
    return { error: "clientUpdates.repositoryDuplicate" } as const
  }
  if (!draft.stable && !draft.beta) {
    return { error: "clientUpdates.channelRequired" } as const
  }
  const source = { ...draft, url }
  const github = original ? status.github.map((item) => item.url === original ? source : item) : [...others, source]
  return { action: { automatic: status.automatic, github } }
}

const installer = /^v\d+(\.\d+){3}(-(beta|test)\.\d+)?:amneziageo[-_.\da-z]+\.(apk|deb|exe)$/i
const authority = /^(?:[a-z\d.-]+|\[[a-f\d:]+\])(?::\d{1,5})?$/i

export function syncAdvice(advice: string, ids: string[], sources: string[], github: GitHubSource[] = []) {
  const repositories = new Set(github.map((source) => repositoryUrl(source.url)?.slice("https://".length)))
  const details = ids.filter((id) => installer.test(id) || (sources.includes(id) && authority.test(id))
    || repositories.has(id.replace(/:(stable|beta)$/, "")))
  return [advice, ...new Set(details)].join("\n")
}
