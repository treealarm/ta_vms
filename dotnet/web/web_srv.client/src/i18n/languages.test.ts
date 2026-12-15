import { describe, expect, it } from 'vitest'
import { DAYJS_LOCALES, LANGUAGES, LANGUAGE_NAMES, initialLanguage, type Lang } from './languages'

const english = 'en-US'
const russian = 'ru-RU'
const german = 'de-DE'
const chinese = 'zh-CN'
const spanish = 'es-ES'
const klingon = 'tlh'

const englishLang: Lang = 'en'
const spanishLang: Lang = 'es'
const russianLang: Lang = 'ru'
const germanLang: Lang = 'de'
const chineseLang: Lang = 'zh'

describe('the language list', () => {
  it('names every language in its own words', () => {
    expect(LANGUAGES.map((language) => LANGUAGE_NAMES[language])).toEqual([
      'English',
      'Español',
      'Русский',
      'Deutsch',
      '中文',
    ])
  })

  it('has a dayjs locale for every language', () => {
    expect(LANGUAGES.map((language) => DAYJS_LOCALES[language])).toEqual([
      'en',
      'es',
      'ru',
      'de',
      'zh-cn',
    ])
  })
})

describe('initialLanguage', () => {
  it('starts in the first preferred language the interface speaks', () => {
    expect(initialLanguage(null, [russian])).toBe(russianLang)
    expect(initialLanguage(null, [english, german])).toBe(englishLang)
    expect(initialLanguage(null, [german])).toBe(germanLang)
    expect(initialLanguage(null, [chinese])).toBe(chineseLang)
    expect(initialLanguage(null, [spanish])).toBe(spanishLang)
  })

  it('ignores region and case in the system language tag', () => {
    expect(initialLanguage(null, ['RU-ru'])).toBe(russianLang)
    expect(initialLanguage(null, ['ZH-TW'])).toBe(chineseLang)
  })

  it('skips a preferred language the interface does not speak', () => {
    expect(initialLanguage(null, [klingon, german])).toBe(germanLang)
  })

  it('starts in English when no preferred language matches', () => {
    expect(initialLanguage(null, [klingon])).toBe(englishLang)
    expect(initialLanguage(null, [])).toBe(englishLang)
  })

  it('keeps a saved choice over the system language', () => {
    expect(initialLanguage(spanishLang, [german])).toBe(spanishLang)
    expect(initialLanguage(chineseLang, [english])).toBe(chineseLang)
  })

  it('ignores a saved value that names no language', () => {
    expect(initialLanguage(klingon, [russian])).toBe(russianLang)
  })
})
