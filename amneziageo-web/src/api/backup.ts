import axios from "axios"
import { useMutation } from "@tanstack/react-query"
import { bare, client } from "./client"

export function useBackup() {
  return useMutation({
    gcTime: 0,
    mutationFn: async (request?: { password: string }) => {
      const options = { responseType: "blob" as const, timeout: 300000 }
      const payload = request && { password: request.password }
      if (request) request.password = ""
      const response = await (payload
        ? client.post<Blob>("/backup/portable", payload, options)
        : client.get<Blob>("/backup", options)).catch(async (error: unknown) => {
        if (axios.isAxiosError(error)) {
          if (error.config) error.config.data = undefined
          if (error.response?.data instanceof Blob && error.response.data.size < 8192) {
            const text = await error.response.data.text()
            if (text.startsWith("{")) error.response.data = JSON.parse(text)
          }
        }
        throw error
      })
      const url = URL.createObjectURL(response.data)
      const link = document.createElement("a")
      link.href = url
      link.download = nameOf(response.headers["content-disposition"])
      link.click()
      window.setTimeout(() => URL.revokeObjectURL(url), 10000)
    },
  })
}

// Hands a backup to the panel, which checks it, puts it in place of its database and starts over on it; settles once
// the panel answers again.
export function useRestore() {
  return useMutation({
    gcTime: 0,
    mutationFn: async (request: { file: File; progress: (share: number) => void; password?: string }) => {
      const { file, progress } = request
      const form = request.password === undefined ? undefined : new FormData()
      if (form) {
        form.append("file", file)
        form.append("password", request.password!)
        request.password = ""
      }
      await client.post("/backup/restore", form ?? file, {
        headers: form ? undefined : { "Content-Type": "application/octet-stream" },
        timeout: 0,
        onUploadProgress: (event) => progress(event.total ? event.loaded / event.total : 0),
      }).catch((error: unknown) => {
        if (axios.isAxiosError(error) && error.config) error.config.data = undefined
        throw error
      })
      await restarted()
    },
  })
}

function nameOf(disposition: unknown): string {
  const text = typeof disposition === "string" ? disposition : ""
  const encoded = /filename\*=UTF-8''([^;]+)/i.exec(text)
  if (encoded) {
    return decodeURIComponent(encoded[1])
  }

  const plain = /filename="?([^";]+)"?/i.exec(text)

  return plain ? plain[1] : "amneziageo-server.db"
}

// Waits for the panel to go down and to answer again, or for a while when it starts over too fast to be seen down.
async function restarted() {
  const started = Date.now()
  let down = false
  while (Date.now() - started < 120000) {
    await pause(1000)
    const up = await bare
      .get("/health", { timeout: 3000 })
      .then(() => true)
      .catch(() => false)
    if (!up) {
      down = true
    } else if (down || Date.now() - started > 20000) {
      return
    }
  }
}

function pause(ms: number) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}
