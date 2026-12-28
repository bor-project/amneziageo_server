import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { client } from "./client"
import type { Endpoint, Target } from "./personal"

export interface GrantSelection {
  pairedAt: string
  revision: string
  selected: Target[]
}

export interface PersonalGrants extends GrantSelection {
  canGrant: boolean
  pendingRevocations: number
  interfaces: Endpoint[]
}

export function usePersonalGrants(serverId: string, pairedAt: string) {
  const cache = useQueryClient()
  const path = `/federation/peers/${encodeURIComponent(serverId)}/personal`
  const queryKey = ["federation", "personal", serverId, pairedAt]
  const query = useQuery({
    queryKey,
    queryFn: async ({ signal }) => {
      const result = await client.get<PersonalGrants>(path, {
        signal,
        validateStatus: (status) => status === 200 || status === 404 || status === 405,
      })
      return result.status === 200 && result.data.pairedAt === pairedAt ? result.data : null
    },
    retry: false,
    staleTime: 0,
    refetchOnWindowFocus: true,
  })
  const save = useMutation({
    mutationFn: (change: GrantSelection) => client.put(path, change, { timeout: 120000 }),
    onSettled: async () => {
      await Promise.all([
        cache.invalidateQueries({ queryKey }),
        cache.invalidateQueries({ queryKey: ["personal"] }),
      ])
    },
  })

  return { query, save }
}
