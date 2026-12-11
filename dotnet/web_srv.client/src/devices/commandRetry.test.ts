import { describe, expect, it } from 'vitest'
import {
  DeduplicationWindowMs,
  isDeduplicationWindowExpired,
  isUnresolved,
  nextAttempt,
  paramsKey,
  requiresRepeatConfirmation,
  type CommandAttempt,
} from './commandRetry'

const commandId = 'set_value'
const freshId = 'request-2'
const firstId = 'request-1'
const params = { value: 10 }
const sentAt = 1_000_000

const firstAttempt = (createdAt = sentAt): CommandAttempt => ({
  requestId: firstId,
  commandId,
  paramsKey: paramsKey(params),
  createdAt,
})

describe('nextAttempt', () => {
  it('starts with the fresh id', () => {
    expect(nextAttempt(null, commandId, params, null, freshId).requestId).toBe(freshId)
  })

  it('keeps the id after a timeout, a transport error or a 503 inside the window', () => {
    const first = firstAttempt()
    const insideWindow = sentAt + DeduplicationWindowMs - 1

    expect(nextAttempt(first, commandId, params, 'timeout', freshId, insideWindow).requestId)
      .toBe(firstId)
    expect(nextAttempt(first, commandId, params, 'transport', freshId, insideWindow).requestId)
      .toBe(firstId)
    expect(nextAttempt(first, commandId, params, 'error', freshId, insideWindow).requestId)
      .toBe(firstId)
  })

  it('does not move the window on a repeated attempt', () => {
    const first = firstAttempt()
    const reused = nextAttempt(first, commandId, params, 'timeout', freshId, sentAt + 60_000)

    expect(reused.createdAt).toBe(sentAt)
  })

  it('issues a new id once the adapter may have forgotten the request', () => {
    const first = firstAttempt()
    const afterWindow = sentAt + DeduplicationWindowMs

    expect(nextAttempt(first, commandId, params, 'timeout', freshId, afterWindow).requestId)
      .toBe(freshId)
    expect(nextAttempt(first, commandId, params, 'error', freshId, afterWindow).createdAt)
      .toBe(afterWindow)
  })

  it('issues a new id once the attempt has a definite answer', () => {
    const first = firstAttempt()

    expect(nextAttempt(first, commandId, params, 'accepted', freshId, sentAt).requestId)
      .toBe(freshId)
    expect(nextAttempt(first, commandId, params, 'rejected', freshId, sentAt).requestId)
      .toBe(freshId)
  })

  it('issues a new id when the parameters change', () => {
    const first = firstAttempt()

    expect(nextAttempt(first, commandId, { value: 900 }, 'timeout', freshId, sentAt).requestId)
      .toBe(freshId)
  })

  it('issues a new id for another command', () => {
    const first = firstAttempt()

    expect(nextAttempt(first, 'set_threshold', params, 'timeout', freshId, sentAt).requestId)
      .toBe(freshId)
  })
})

describe('isDeduplicationWindowExpired', () => {
  it('is closed until the contract window passes', () => {
    expect(isDeduplicationWindowExpired(null)).toBe(false)
    expect(isDeduplicationWindowExpired(firstAttempt(), sentAt + DeduplicationWindowMs - 1))
      .toBe(false)
  })

  it('is open at the end of the window', () => {
    expect(isDeduplicationWindowExpired(firstAttempt(), sentAt + DeduplicationWindowMs))
      .toBe(true)
  })
})

describe('isUnresolved', () => {
  it('covers a missing outcome and every lost answer', () => {
    for (const outcome of [null, 'timeout', 'transport', 'error'] as const) {
      expect(isUnresolved(outcome)).toBe(true)
    }
    for (const outcome of ['accepted', 'rejected'] as const) {
      expect(isUnresolved(outcome)).toBe(false)
    }
  })
})

describe('requiresRepeatConfirmation', () => {
  const expired = true
  const insideWindow = false

  it('asks before repeating a non-idempotent command that already ran', () => {
    expect(requiresRepeatConfirmation(false, 'accepted', insideWindow)).toBe(true)
    expect(requiresRepeatConfirmation(false, 'rejected', insideWindow)).toBe(true)
  })

  it('does not ask while the previous attempt can still be deduplicated', () => {
    expect(requiresRepeatConfirmation(false, 'timeout', insideWindow)).toBe(false)
    expect(requiresRepeatConfirmation(false, 'transport', insideWindow)).toBe(false)
    expect(requiresRepeatConfirmation(false, 'error', insideWindow)).toBe(false)
    expect(requiresRepeatConfirmation(false, null, insideWindow)).toBe(false)
  })

  it('asks once the window has expired: the repeat is a new command', () => {
    expect(requiresRepeatConfirmation(false, 'timeout', expired)).toBe(true)
    expect(requiresRepeatConfirmation(false, 'transport', expired)).toBe(true)
    expect(requiresRepeatConfirmation(false, 'error', expired)).toBe(true)
  })

  it('never asks for an idempotent command', () => {
    expect(requiresRepeatConfirmation(true, 'accepted', insideWindow)).toBe(false)
    expect(requiresRepeatConfirmation(true, 'rejected', expired)).toBe(false)
    expect(requiresRepeatConfirmation(true, 'timeout', expired)).toBe(false)
  })
})
