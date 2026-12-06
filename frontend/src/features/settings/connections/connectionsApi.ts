import { api } from '../../../api/client'
import type { components } from '../../../api/schema'

/** An app connected through OAuth (the Claude connector). */
export type Connection = components['schemas']['ConnectionResponse']

/** A failed call (status 0: the server was not reached). */
export class ConnectionsApiError extends Error {
  readonly status: number

  constructor(status: number) {
    super(status === 0 ? 'Sem conexão com o servidor. Tente de novo.' : 'Não foi possível falar com o servidor. Tente de novo.')
    this.status = status
    this.name = 'ConnectionsApiError'
  }
}

type Outcome<T> = { data?: T; error?: unknown; response: Response }

async function call<T>(send: () => Promise<Outcome<T>>): Promise<T> {
  let outcome: Outcome<T>
  try {
    outcome = await send()
  } catch {
    throw new ConnectionsApiError(0)
  }
  if (!outcome.response.ok) throw new ConnectionsApiError(outcome.response.status)
  return outcome.data as T
}

const ROOT = '/api/oauth/connections'

/** Configurações → Conexões, over REST (online only). */
export const connectionsApi = {
  list: () => call<Connection[]>(() => api.GET(ROOT)),
  disconnect: (id: string) => call<undefined>(() => api.DELETE(`${ROOT}/{id}`, { params: { path: { id } } })),
}
