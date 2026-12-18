import { describe, expect, it } from 'vitest'
import { LANGUAGES, type Lang } from './languages'
import de from './locales/de/translation.json'
import deRaw from './locales/de/translation.json?raw'
import en from './locales/en/translation.json'
import enRaw from './locales/en/translation.json?raw'
import es from './locales/es/translation.json'
import esRaw from './locales/es/translation.json?raw'
import ru from './locales/ru/translation.json'
import ruRaw from './locales/ru/translation.json?raw'
import zh from './locales/zh/translation.json'
import zhRaw from './locales/zh/translation.json?raw'

type Json = { [key: string]: Json | string }
type Locale = { document: Json; source: string }

const sourceLanguage: Lang = 'en'

const locales: Record<Lang, Locale> = {
  en: { document: en as Json, source: enRaw },
  es: { document: es as Json, source: esRaw },
  ru: { document: ru as Json, source: ruRaw },
  de: { document: de as Json, source: deRaw },
  zh: { document: zh as Json, source: zhRaw },
}

const pluralSuffix = /_(zero|one|two|few|many|other)$/

function flatten(document: Json, prefix = ''): Map<string, string> {
  const entries = new Map<string, string>()
  for (const [key, value] of Object.entries(document)) {
    const path = prefix ? `${prefix}.${key}` : key
    if (typeof value === 'string') {
      entries.set(path, value)
    } else {
      for (const [childPath, childValue] of flatten(value, path)) {
        entries.set(childPath, childValue)
      }
    }
  }
  return entries
}

/**
 * Finds keys that appear more than once in the same JSON object. JSON.parse keeps only the last
 * one silently, so the duplicate check has to read the text before it is parsed into an object.
 */
function duplicateKeys(source: string): string[] {
  const duplicates: string[] = []
  let index = 0

  function skipWhitespace(): void {
    while (index < source.length && /\s/.test(source[index])) index += 1
  }

  function readString(): string {
    const start = index
    index += 1
    while (index < source.length) {
      const char = source[index]
      if (char === '\\') {
        index += 2
        continue
      }
      index += 1
      if (char === '"') {
        return JSON.parse(source.slice(start, index)) as string
      }
    }
    throw new Error(`unterminated string at ${start}`)
  }

  function readObject(path: string): void {
    index += 1
    const seen = new Set<string>()
    skipWhitespace()
    if (source[index] === '}') {
      index += 1
      return
    }
    for (;;) {
      skipWhitespace()
      const key = readString()
      const keyPath = path ? `${path}.${key}` : key
      if (seen.has(key)) duplicates.push(keyPath)
      seen.add(key)
      skipWhitespace()
      if (source[index] !== ':') throw new Error(`expected ':' at ${index}`)
      index += 1
      readValue(keyPath)
      skipWhitespace()
      const separator = source[index]
      if (separator === ',') {
        index += 1
        continue
      }
      if (separator === '}') {
        index += 1
        return
      }
      throw new Error(`expected ',' or '}' at ${index}`)
    }
  }

  function readArray(path: string): void {
    index += 1
    skipWhitespace()
    if (source[index] === ']') {
      index += 1
      return
    }
    let element = 0
    for (;;) {
      readValue(`${path}[${element}]`)
      element += 1
      skipWhitespace()
      const separator = source[index]
      if (separator === ',') {
        index += 1
        continue
      }
      if (separator === ']') {
        index += 1
        return
      }
      throw new Error(`expected ',' or ']' at ${index}`)
    }
  }

  function readValue(path: string): void {
    skipWhitespace()
    const char = source[index]
    if (char === '{') {
      readObject(path)
    } else if (char === '[') {
      readArray(path)
    } else if (char === '"') {
      readString()
    } else {
      while (index < source.length && !/[\s,\]}]/.test(source[index])) index += 1
    }
  }

  readValue('')
  skipWhitespace()
  if (index !== source.length) throw new Error(`unexpected content at ${index}`)
  return duplicates
}

function pluralParts(key: string): { base: string; suffix: string } | null {
  const match = pluralSuffix.exec(key)
  return match ? { base: key.slice(0, match.index), suffix: match[1] } : null
}

const englishKeys = [...flatten(locales[sourceLanguage].document).keys()]

/**
 * The keys a locale needs to render English's key set completely. A plural base has to be present
 * in every CLDR category the locale selects for cardinal numbers, so `ru` also has `_few`/`_many`,
 * `zh` only `_other`, and `es` also `_many` for counts divisible by a million. `_zero` is not a
 * CLDR category: it is i18next's special form for `count: 0`, so an English `_zero` key keeps that
 * form in every locale beside the locale's ordinary plural forms.
 */
function expectedKeys(language: Lang, sourceKeys: readonly string[] = englishKeys): Set<string> {
  const categories = new Intl.PluralRules(language).resolvedOptions().pluralCategories
  const keys = new Set<string>()
  for (const key of sourceKeys) {
    const parts = pluralParts(key)
    if (parts === null) {
      keys.add(key)
    } else if (parts.suffix === 'zero') {
      keys.add(key)
    } else {
      for (const category of categories) keys.add(`${parts.base}_${category}`)
    }
  }
  return keys
}

describe('locale key parity', () => {
  it.each(LANGUAGES)('%s has no duplicate JSON keys', (language) => {
    expect(duplicateKeys(locales[language].source)).toEqual([])
  })

  it.each(LANGUAGES)('%s has a non-empty translation for every key', (language) => {
    const empty = [...flatten(locales[language].document)]
      .filter(([, value]) => value.trim() === '')
      .map(([key]) => key)
    expect(empty).toEqual([])
  })

  it.each(LANGUAGES)('%s matches the English key set for its CLDR plural categories', (language) => {
    const expected = expectedKeys(language)
    const actual = new Set(flatten(locales[language].document).keys())
    const missing = [...expected].filter((key) => !actual.has(key)).sort()
    const unexpected = [...actual].filter((key) => !expected.has(key)).sort()
    expect({ missing, unexpected }).toEqual({ missing: [], unexpected: [] })
  })
})

describe('expected plural keys', () => {
  const base = 'notifications'
  const oneKey = `${base}_one`
  const otherKey = `${base}_other`
  const zeroKey = `${base}_zero`
  const englishKeysWithZero = [oneKey, otherKey, zeroKey]

  it("includes an English _zero override in each locale's expected key set", () => {
    for (const language of LANGUAGES) {
      expect([...expectedKeys(language, englishKeysWithZero)]).toContain(zeroKey)
    }
  })

  it('combines the _zero form with the locale CLDR categories', () => {
    expect([...expectedKeys('ru', englishKeysWithZero)].sort()).toEqual([
      `${base}_few`,
      `${base}_many`,
      oneKey,
      otherKey,
      zeroKey,
    ].sort())
  })

  it('does not invent CLDR forms from a _zero override alone', () => {
    expect([...expectedKeys('ru', [zeroKey])]).toEqual([zeroKey])
  })
})
