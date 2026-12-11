import { describe, expect, it } from 'vitest'
import {
  nextAttempt,
  paramsKey,
  requiresRepeatConfirmation,
  type CommandAttempt,
} from './commandRetry'

const commandId = 'set_value'
const freshId = 'request-2'
const firstId = 'request-1'
const params = { value: 10 }

describe('nextAttempt', () => {
  it('starts with the fresh id', () => {
    expect(nextAttempt(null, commandId, params, null, freshId).requestId).toBe(freshId)
  })

  it('keeps the id after a timeout, a transport error or a 503', () => {
    const first: CommandAttempt = {
      requestId: firstId,
      commandId,
      paramsKey: paramsKey(params),
    }

    expect(nextAttempt(first, commandId, params, 'timeout', freshId).requestId).toBe(firstId)
    expect(nextAttempt(first, commandId, params, 'transport', freshId).requestId).toBe(firstId)
    expect(nextAttempt(first, commandId, params, 'error', freshId).requestId).toBe(firstId)
  })

  it('issues a new id once the attempt has a definite answer', () => {
    const first: CommandAttempt = {
      requestId: firstId,
      commandId,
      paramsKey: paramsKey(params),
    }

    expect(nextAttempt(first, commandId, params, 'accepted', freshId).requestId).toBe(freshId)
    expect(nextAttempt(first, commandId, params, 'rejected', freshId).requestId).toBe(freshId)
  })

  it('issues a new id when the parameters change', () => {
    const first: CommandAttempt = {
      requestId: firstId,
      commandId,
      paramsKey: paramsKey(params),
    }

    expect(nextAttempt(first, commandId, { value: 900 }, 'timeout', freshId).requestId)
      .toBe(freshId)
  })
})

describe('requiresRepeatConfirmation', () => {
  it('asks before repeating a non-idempotent command that already ran', () => {
    expect(requiresRepeatConfirmation(false, 'accepted')).toBe(true)
    expect(requiresRepeatConfirmation(false, 'rejected')).toBe(true)
  })

  it('does not ask while the previous attempt is unresolved', () => {
    expect(requiresRepeatConfirmation(false, 'timeout')).toBe(false)
    expect(requiresRepeatConfirmation(false, 'transport')).toBe(false)
    expect(requiresRepeatConfirmation(false, 'error')).toBe(false)
    expect(requiresRepeatConfirmation(false, null)).toBe(false)
  })

  it('never asks for an idempotent command', () => {
    expect(requiresRepeatConfirmation(true, 'accepted')).toBe(false)
    expect(requiresRepeatConfirmation(true, 'rejected')).toBe(false)
  })
})
