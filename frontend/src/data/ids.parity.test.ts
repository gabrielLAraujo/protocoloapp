import { describe, expect, it } from 'vitest'
import { adherenceLogId, checkinIdForDate } from './ids'

interface IdCases {
  checkins: { user_id: string; date: string; id: string }[]
  adherence: { user_id: string; date: string; target_type: string; target_key: string; id: string }[]
}

// A glob, not a static import: the fixture lives at the repository root, outside the Docker build context of the front.
// The server's CheckinIdsTests run the same file.
const files = import.meta.glob<IdCases>('../../../fixtures/id-cases.json', { eager: true, import: 'default' })
const fixture = Object.values(files)[0]

describe('deterministic ids (shared fixture fixtures/id-cases.json)', () => {
  it('loads the shared cases', () => {
    expect(Object.keys(files)).toHaveLength(1)
    expect(fixture?.checkins.length).toBeGreaterThan(0)
    expect(fixture?.adherence.length).toBeGreaterThan(0)
  })

  it('check-in ids match', () => {
    for (const c of fixture?.checkins ?? []) expect(checkinIdForDate(c.user_id, c.date)).toBe(c.id)
  })

  it('adherence ids match', () => {
    for (const c of fixture?.adherence ?? []) expect(adherenceLogId(c.user_id, c.date, c.target_type, c.target_key)).toBe(c.id)
  })
})
