import { describe, expect, it } from 'vitest'
import { loadCommandRecord, saveCommandRecord } from './commandAttempts'
import type { CommandAttempt } from './commandRetry'

const commandId = 'set_value'

const attempt = (requestId: string, createdAt: number): CommandAttempt => ({
  requestId,
  commandId,
  paramsKey: '[]',
  createdAt,
})

describe('command attempt records', () => {
  it('are kept per device and per command', () => {
    saveCommandRecord('device-a', commandId, {
      attempt: attempt('a-set', 1),
      outcome: 'error',
      display: { accepted: false, error: 'lost' },
    })
    saveCommandRecord('device-b', commandId, {
      attempt: attempt('b-set', 2),
      outcome: 'timeout',
    })

    expect(loadCommandRecord('device-a', commandId)?.attempt?.requestId).toBe('a-set')
    expect(loadCommandRecord('device-b', commandId)?.attempt?.requestId).toBe('b-set')
    expect(loadCommandRecord('device-a', 'set_threshold')).toBeNull()
    expect(loadCommandRecord('device-c', commandId)).toBeNull()
  })

  it('keeps the display of the last answer with the attempt', () => {
    saveCommandRecord('device-display', commandId, {
      attempt: attempt('shown', 1),
      outcome: 'accepted',
      display: { accepted: true, error: '', result: { value: 10 } },
    })

    expect(loadCommandRecord('device-display', commandId)?.display)
      .toEqual({ accepted: true, error: '', result: { value: 10 } })
  })

  it('replaces the record for the same device and command', () => {
    saveCommandRecord('device-replace', commandId, {
      attempt: attempt('first', 1),
      outcome: 'accepted',
    })
    saveCommandRecord('device-replace', commandId, {
      attempt: attempt('second', 2),
      outcome: 'error',
    })

    expect(loadCommandRecord('device-replace', commandId)?.attempt?.requestId).toBe('second')
  })

  it('prunes records untouched for a day', () => {
    const day = 24 * 60 * 60 * 1000
    saveCommandRecord('device-stale', commandId, { attempt: attempt('stale', 0), outcome: null }, 0)
    saveCommandRecord(
      'device-fresh', commandId, { attempt: attempt('fresh', day + 1), outcome: null }, day + 1)

    expect(loadCommandRecord('device-stale', commandId)).toBeNull()
    expect(loadCommandRecord('device-fresh', commandId)?.attempt?.requestId).toBe('fresh')
  })
})
