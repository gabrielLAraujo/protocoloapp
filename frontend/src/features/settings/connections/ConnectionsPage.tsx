import { useEffect, useState } from 'react'
import { Button } from '../../../ui/Button'
import { ListRow } from '../../../ui/ListRow'
import { Sheet } from '../../../ui/Sheet'
import { ACTION_ROW, cardClasses } from '../../../ui/styles'
import { useSync } from '../../sync/syncContext'
import { shortDateTime } from '../hevy/hevyCopy'
import { ConnectionsApiError, connectionsApi, type Connection } from './connectionsApi'

type Loaded = { status: 'loading' } | { status: 'error'; text: string } | { status: 'ok'; connections: Connection[] }

const textOf = (error: unknown) => (error instanceof ConnectionsApiError ? error.message : 'Não foi possível falar com o servidor. Tente de novo.')

/** "05/12/2026" for an ISO date-time, in the device's time zone. */
function day(iso: string): string {
  const d = new Date(iso)
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}/${d.getFullYear()}`
}

function subtitleOf(c: Connection): string {
  const connected = `Conectado em ${day(c.connectedAt)}`
  return c.lastUsedAt ? `${connected} · Último uso ${shortDateTime(c.lastUsedAt)}` : connected
}

function DisconnectSheet({ connection, onCancel, onDone }: { connection: Connection; onCancel(): void; onDone(): void }) {
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const confirm = async () => {
    setBusy(true)
    setError(null)
    try {
      await connectionsApi.disconnect(connection.id)
      onDone()
    } catch (err) {
      console.error('connections: could not disconnect', err instanceof ConnectionsApiError ? err.status : 'unknown')
      setError(textOf(err))
    } finally {
      setBusy(false)
    }
  }

  return (
    <Sheet title="Desconectar" onCancel={onCancel}>
      <div className="grid gap-4">
        <p className="text-sm text-muted">
          {connection.clientName} perde o acesso ao ProtocoloApp na hora. Para usar de novo, conecte outra vez pelo app.
        </p>
        <div className={ACTION_ROW}>
          {error && (
            <p role="alert" className="text-sm text-danger">
              {error}
            </p>
          )}
          <Button onClick={onCancel}>Cancelar</Button>
          <Button variant="danger" loading={busy} onClick={() => void confirm()}>
            Desconectar
          </Button>
        </div>
      </div>
    </Sheet>
  )
}

/** Configurações → Conexões: the apps connected through OAuth (the Claude connector), each one with "Desconectar". */
export function ConnectionsPage() {
  const { online } = useSync()
  const [loaded, setLoaded] = useState<Loaded>({ status: 'loading' })
  const [confirming, setConfirming] = useState<Connection | null>(null)

  const [reloads, setReloads] = useState(0)
  const reload = () => {
    setLoaded({ status: 'loading' })
    setReloads((n) => n + 1)
  }

  useEffect(() => {
    if (!online) return
    let cancelled = false
    connectionsApi
      .list()
      .then((connections) => !cancelled && setLoaded({ status: 'ok', connections }))
      .catch((err: unknown) => {
        console.error('connections: could not load', err instanceof ConnectionsApiError ? err.status : 'unknown')
        if (!cancelled) setLoaded({ status: 'error', text: textOf(err) })
      })
    return () => {
      cancelled = true
    }
  }, [online, reloads])

  return (
    <section className="grid gap-6">
      <h1 className="text-xl font-bold">Conexões</h1>
      <p className="text-sm text-muted">
        Apps que você conectou ao ProtocoloApp, como o Claude. Eles leem o seu dia e registram check-ins, marcações e desvios.
      </p>
      {!online ? (
        <p className="text-sm text-muted">Sem conexão. Tente de novo quando estiver online.</p>
      ) : loaded.status === 'loading' ? (
        <p className="text-sm text-muted">Carregando…</p>
      ) : loaded.status === 'error' ? (
        <div className="grid gap-3">
          <p role="alert" className="text-sm text-danger">
            {loaded.text}
          </p>
          <div>
            <Button onClick={reload}>Tentar de novo</Button>
          </div>
        </div>
      ) : loaded.connections.length === 0 ? (
        <p className="text-sm text-muted">Nenhum app conectado.</p>
      ) : (
        <ul aria-label="Apps conectados" className={cardClasses({ tone: 'list' })}>
          {loaded.connections.map((c) => (
            <li key={c.id}>
              <ListRow
                title={c.clientName}
                subtitle={subtitleOf(c)}
                trailing={
                  <Button size="sm" variant="danger" onClick={() => setConfirming(c)}>
                    Desconectar
                  </Button>
                }
              />
            </li>
          ))}
        </ul>
      )}
      {confirming && (
        <DisconnectSheet
          connection={confirming}
          onCancel={() => setConfirming(null)}
          onDone={() => {
            setConfirming(null)
            reload()
          }}
        />
      )}
    </section>
  )
}
