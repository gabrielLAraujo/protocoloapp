import { describe, expect, it } from 'vitest'
import type { AdherenceTargetType, DayKind, DayPlan } from './dayPlan'
import { buildDayInfo, dayScore } from './progress'
import type { TargetStatus } from './targetStatus'

interface FixtureCase {
  name: string
  day_type: DayKind
  targets: { type: AdherenceTargetType; key: string; time: string | null }[]
  statuses: Record<string, TargetStatus>
  /** null: a closed day; otherwise today at this HH:mm. */
  clock: string | null
  cardio_optional: boolean
  deviations: number
  expected: {
    score: { done: number; partial: number; planned: number; ratio: number | null }
    diet: { done: number; partial: number; planned: number }
  }
}

// A glob, not a static import: the fixture lives at the repository root, outside the Docker build context of the front.
// The server's DayScoreTests run the same file.
const files = import.meta.glob<{ cases: FixtureCase[] }>('../../../fixtures/day-score-cases.json', { eager: true, import: 'default' })
const cases = Object.values(files)[0]?.cases ?? []

function planOf(c: FixtureCase): DayPlan {
  return {
    dayType: c.day_type,
    workoutDayKey: null,
    targets: c.targets.map((t) => ({ type: t.type, key: t.key, label: t.key, slot: null, time: t.time, reminderEnabled: false })),
  }
}

function nowOf(clock: string): Date {
  const [h, m] = clock.split(':').map(Number)
  return new Date(2026, 0, 31, h, m)
}

describe('dayScore and buildDayInfo (shared fixture fixtures/day-score-cases.json)', () => {
  it('loads the shared cases, uniquely named', () => {
    expect(Object.keys(files)).toHaveLength(1)
    expect(cases.length).toBeGreaterThanOrEqual(8)
    expect(new Set(cases.map((c) => c.name)).size).toBe(cases.length)
  })

  it.each(cases.map((c) => [c.name, c] as const))('%s', (_name, c) => {
    const plan = planOf(c)
    const statuses = new Map(Object.entries(c.statuses))
    const isToday = c.clock !== null
    const now = c.clock === null ? new Date(2026, 0, 31, 23, 59) : nowOf(c.clock)

    const score = dayScore(plan, statuses, { isToday, now, cardioOptional: c.cardio_optional, deviations: c.deviations })
    expect(score.done).toBe(c.expected.score.done)
    expect(score.partial).toBe(c.expected.score.partial)
    expect(score.planned).toBe(c.expected.score.planned)
    if (c.expected.score.ratio === null) expect(score.ratio).toBeNull()
    else expect(score.ratio).toBeCloseTo(c.expected.score.ratio, 10)

    const info = buildDayInfo(
      {
        date: '2026-01-31',
        when: isToday ? 'today' : 'past',
        plan,
        statuses,
        checkinParts: { morning: false, evening: false },
        waterL: null,
        cardioOptional: c.cardio_optional,
        deviations: c.deviations,
      },
      now,
    )
    expect(info.diet).toEqual(c.expected.diet)
  })
})
