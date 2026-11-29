import { describe, expect, it } from 'vitest'
import {
  availableLanguages,
  initialLanguage,
  nextLanguage,
  systemHasRussian,
  type Lang,
} from './languages'

const english = 'en-US'
const russian = 'ru-RU'
const german = 'de-DE'

const englishLang: Lang = 'en'
const spanishLang: Lang = 'es'
const russianLang: Lang = 'ru'

describe('systemHasRussian', () => {
  it('says no when no preferred language is Russian', () => {
    expect(systemHasRussian([english, german])).toBe(false)
  })

  it('says yes when Russian is any of the preferred languages', () => {
    expect(systemHasRussian([english, russian])).toBe(true)
  })

  it('ignores case and region in the Russian tag', () => {
    expect(systemHasRussian(['RU-ru'])).toBe(true)
  })
})

describe('availableLanguages', () => {
  it('offers English and Spanish without Russian on the system', () => {
    expect(availableLanguages([english])).toEqual([englishLang, spanishLang])
  })

  it('adds Russian to a Russian system', () => {
    expect(availableLanguages([russian])).toEqual([englishLang, spanishLang, russianLang])
  })
})

describe('initialLanguage', () => {
  it('starts in Russian on a Russian system without a saved choice', () => {
    expect(initialLanguage(null, [russian])).toBe(russianLang)
  })

  it('starts in English on any other system without a saved choice', () => {
    expect(initialLanguage(null, [english])).toBe(englishLang)
  })

  it('keeps a saved choice this system offers', () => {
    expect(initialLanguage(spanishLang, [russian])).toBe(spanishLang)
  })

  it('ignores a saved Russian on a system that does not offer it', () => {
    expect(initialLanguage(russianLang, [english])).toBe(englishLang)
  })

  it('ignores a saved value that names no language', () => {
    expect(initialLanguage('klingon', [russian])).toBe(russianLang)
  })
})

describe('nextLanguage', () => {
  it('cycles between English and Spanish on a system without Russian', () => {
    const available = availableLanguages([english])
    expect(nextLanguage(englishLang, available)).toBe(spanishLang)
    expect(nextLanguage(spanishLang, available)).toBe(englishLang)
  })

  it('cycles through Russian on a Russian system', () => {
    const available = availableLanguages([russian])
    expect(nextLanguage(englishLang, available)).toBe(spanishLang)
    expect(nextLanguage(spanishLang, available)).toBe(russianLang)
    expect(nextLanguage(russianLang, available)).toBe(englishLang)
  })
})
