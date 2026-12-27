// Keep 64-bit integer literals separate from quoted values and object keys.
const tokens = /"(?:[^"\\]|\\.)*"(?:\s*:)?|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?/g

export function readXrayJson(body: unknown) {
  return typeof body === "string" && body ? parseXrayJson(body) : body
}

export function parseXrayJson(text: string) {
  if (!/\d{16}/.test(text)) return JSON.parse(text)

  const tagged = text.replace(tokens, (token) => {
    if (token.endsWith('"')) return '"s' + token.slice(1)
    if (/^-?[1-9]\d{15,}$/.test(token) && !Number.isSafeInteger(Number(token))) return '"n' + token + '"'
    return token
  })
  return JSON.parse(tagged, (_key, value) => {
    if (typeof value !== "string") return value
    return value.startsWith("n") ? BigInt(value.slice(1)) : value.slice(1)
  })
}

export function stringifyXrayJson(data: unknown, space?: number) {
  const tagged = JSON.stringify(data, (_key, value) => {
    if (typeof value === "bigint") return "n" + value
    return typeof value === "string" ? "s" + value : value
  }, space)
  return tagged.replace(tokens, (token) => {
    if (token.startsWith('"n') && token.endsWith('"')) return token.slice(2, -1)
    return token.startsWith('"s') && token.endsWith('"') ? '"' + token.slice(2) : token
  })
}
