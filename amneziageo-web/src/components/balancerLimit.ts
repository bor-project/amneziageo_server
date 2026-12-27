export function parseMemberLimit(text: string): number | null {
  const digits = text.trim()
  const value = Number(digits)
  return /^\d+$/.test(digits) && value >= 1 && value <= 2147483647 ? value : null
}

export function canJoinBalancer(members: string[], maxMembers?: number, existing?: string): boolean {
  if (existing !== undefined && members.includes(existing)) { return true }
  return maxMembers !== undefined && members.length < maxMembers
}
