import { describe, expect, it } from 'vitest'
import { createRequestGate } from './requestGate'

const firstRequest = 1

describe('requestGate', () => {
  it('keeps the answer of a slower earlier request from overwriting the later one', () => {
    const gate = createRequestGate()
    const slower = gate.begin()
    const later = gate.begin()

    expect(gate.isCurrent(slower)).toBe(false)
    expect(gate.isCurrent(later)).toBe(true)
  })

  it('drops an answer that arrives after the gate has closed', () => {
    const gate = createRequestGate()
    const abandoned = gate.begin()
    gate.close()

    expect(gate.isCurrent(abandoned)).toBe(false)
  })

  it('does not let a request for the previous object land in the run that replaced it', () => {
    // The screen leaves node A for node B while A's answer is still in flight.
    const runForA = createRequestGate()
    const tokenA = runForA.begin()
    runForA.close()

    const runForB = createRequestGate()
    const tokenB = runForB.begin()

    expect(runForA.isCurrent(tokenA)).toBe(false)
    expect(runForB.isCurrent(tokenB)).toBe(true)
    // A token is only meaningful against the gate that issued it: the two runs number their own
    // requests independently, so a shared counter would let A's token match B's current one.
    expect(tokenB).toBe(firstRequest)
  })
})
