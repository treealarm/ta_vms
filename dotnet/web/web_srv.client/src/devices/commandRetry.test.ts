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
  const insideWindow = sentAt
  const afterWindow = sentAt + DeduplicationWindowMs

  it('does not ask for a first attempt', () => {
    const next = nextAttempt(null, commandId, params, null, freshId, insideWindow)

    expect(requiresRepeatConfirmation(false, null, next)).toBe(false)
  })

  it('does not ask when the same request is retried inside the window', () => {
    const previous = firstAttempt()
    const next = nextAttempt(previous, commandId, params, 'error', freshId, insideWindow)

    expect(requiresRepeatConfirmation(false, previous, next)).toBe(false)
  })

  it('asks when a definite result starts a new request', () => {
    const previous = firstAttempt()

    for (const outcome of ['accepted', 'rejected'] as const) {
      const next = nextAttempt(previous, commandId, params, outcome, freshId, insideWindow)
      expect(requiresRepeatConfirmation(false, previous, next)).toBe(true)
    }
  })

  it('asks when changed parameters start a new request after an unresolved attempt', () => {
    const previous = firstAttempt()
    const next = nextAttempt(previous, commandId, { value: 900 }, 'error', freshId, insideWindow)

    expect(next.requestId).toBe(freshId)
    expect(requiresRepeatConfirmation(false, previous, next)).toBe(true)
  })

  it('asks when the window expired and the repeat starts a new request', () => {
    const previous = firstAttempt()
    const next = nextAttempt(previous, commandId, params, 'timeout', freshId, afterWindow)

    expect(requiresRepeatConfirmation(false, previous, next)).toBe(true)
  })

  it('never asks for an idempotent command', () => {
    const previous = firstAttempt()
    const next = nextAttempt(previous, commandId, { value: 900 }, 'accepted', freshId, insideWindow)

    expect(requiresRepeatConfirmation(true, previous, next)).toBe(false)
  })
})
