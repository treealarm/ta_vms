import type { TFunction } from 'i18next'
import { describe, expect, it } from 'vitest'
import { translateKey } from './translateKey'

const knownKey = 'deviceKind.testSensor'
const knownText = 'Test sensor'
const rawKey = 'a.b.c'
const fallback = 'test sensor'

// A locale that has the key.
const translated = ((key: string) =>
  key === knownKey ? knownText : key) as unknown as TFunction

// A locale that has never heard of the key and returns it unchanged: the helper still must not
// put "a.b.c" on the screen.
const missing = ((key: string) => key) as unknown as TFunction

describe('translateKey', () => {
  it('translates a known key', () => {
    expect(translateKey(translated, knownKey, fallback)).toBe(knownText)
  })

  it('falls back to the readable name, never the raw key', () => {
    expect(translateKey(missing, rawKey, fallback)).toBe(fallback)
    expect(translateKey(missing, rawKey, fallback)).not.toBe(rawKey)
  })

  it('uses the fallback when the manifest declares no key', () => {
    expect(translateKey(translated, '', fallback)).toBe(fallback)
    expect(translateKey(translated, null, fallback)).toBe(fallback)
  })
})
