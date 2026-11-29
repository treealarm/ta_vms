/**
 * Which interface languages exist, and which one the interface starts in.
 *
 * Every language is offered in the menu to everyone; the system's preferred languages only decide
 * where a first visit starts.
 */

export type Lang = 'en' | 'es' | 'ru' | 'de' | 'zh'

/** Every language the interface is translated into, in the order the menu lists them. */
export const LANGUAGES: readonly Lang[] = ['en', 'es', 'ru', 'de', 'zh']

/** The language a system that prefers none of {@link LANGUAGES} starts in. */
export const DEFAULT_LANGUAGE: Lang = 'en'

/**
 * Native names for the language menu. A menu item is read by someone who may not read the current
 * interface language yet, so it is never translated into the language being left.
 */
export const LANGUAGE_NAMES: Record<Lang, string> = {
  en: 'English',
  es: 'Español',
  ru: 'Русский',
  de: 'Deutsch',
  zh: '中文',
}

/** The dayjs locale that carries each language's month and weekday names. */
export const DAYJS_LOCALES: Record<Lang, string> = {
  en: 'en',
  es: 'es',
  ru: 'ru',
  de: 'de',
  zh: 'zh-cn',
}

/** The interface language a system language tag belongs to, region and case aside. */
function languageOf(tag: string): Lang | null {
  const prefix = tag.toLowerCase().split('-')[0]
  return LANGUAGES.find((language) => language === prefix) ?? null
}

/**
 * The language to start in: the saved choice when it is one of the languages, otherwise the first
 * preferred system language that is, otherwise English.
 */
export function initialLanguage(saved: string | null, systemLanguages: readonly string[]): Lang {
  const remembered = LANGUAGES.find((language) => language === saved)
  if (remembered) return remembered
  for (const tag of systemLanguages) {
    const language = languageOf(tag)
    if (language) return language
  }
  return DEFAULT_LANGUAGE
}

/** The languages the OS/browser prefers, in order; `navigator.languages` is empty in some browsers. */
export function browserLanguages(): readonly string[] {
  return navigator.languages?.length ? navigator.languages : [navigator.language]
}
