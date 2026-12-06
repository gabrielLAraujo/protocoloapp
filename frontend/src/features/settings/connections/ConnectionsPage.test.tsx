import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { json, mockFetch, type Handler } from '../../../test/fetch-mock'
import { setupApp } from '../../testSupport'
import type { Connection } from './connectionsApi'
import { ConnectionsPage } from './ConnectionsPage'

const claude: Connection = {
  id: '00000000-0000-4000-8000-0000000000c1',
  clientName: 'Claude',
  connectedAt: '2026-12-05T20:00:00Z',
  lastUsedAt: null,
}

async function open(routes: Record<string, Handler>) {
  const calls = mockFetch(routes)
  const app = await setupApp()
  vi.spyOn(app.engine, 'runOnce').mockResolvedValue(undefined as never)
  app.view(<ConnectionsPage />)
  return { ...app, calls }
}

describe('ConnectionsPage', () => {
  it('says when no app is connected', async () => {
    await open({ 'GET /api/oauth/connections': () => json([]) })

    expect(await screen.findByText('Nenhum app conectado.')).toBeInTheDocument()
  })

  it('lists a connection and disconnects it after confirming', async () => {
    let connections = [claude]
    const { calls } = await open({
      'GET /api/oauth/connections': () => json(connections),
      [`DELETE /api/oauth/connections/${claude.id}`]: () => {
        connections = []
        return new Response(null, { status: 204 })
      },
    })

    const list = await screen.findByRole('list', { name: 'Apps conectados' })
    expect(within(list).getByText('Claude')).toBeInTheDocument()
    expect(within(list).getByText(/Conectado em/)).toBeInTheDocument()

    await userEvent.click(within(list).getByRole('button', { name: 'Desconectar' }))
    const dialog = await screen.findByRole('dialog')
    await userEvent.click(within(dialog).getByRole('button', { name: 'Desconectar' }))

    expect(await screen.findByText('Nenhum app conectado.')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE')).toBe(true)
  })

  it('offline: says it needs the internet and calls nothing', async () => {
    vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    const { calls } = await open({})

    expect(await screen.findByText(/Sem conexão/)).toBeInTheDocument()
    expect(calls.filter((c) => c.path.startsWith('/api/oauth'))).toHaveLength(0)
  })
})
