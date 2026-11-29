/**
 * Which interface languages exist, and which of them this system may use.
 *
 * Russian is translated but deliberately not offered to everyone: the product is sold to the USA,
 * so the language appears — in the toggle and as the start-up default — only when the system
 * itself prefers Russian.
 */

export type Lang = 'en' | 'es' | 'ru'

/** Languages every system gets. Russian joins them through {@link availableLanguages}. */
export const BASE_LANGUAGES: readonly Lang[] = ['en', 'es']

/** The language a system without Russian starts in and the toggle falls back to. */
export const DEFAULT_LANGUAGE: Lang = 'en'

/** True when any preferred system language is Russian, region and case aside. */
export function systemHasRussian(systemLanguages: readonly string[]): boolean {
  return systemLanguages.some((language) => language.toLowerCase().startsWith('ru'))
}

/** The languages the toggle cycles through on this system. */
export function availableLanguages(systemLanguages: readonly string[]): Lang[] {
  return systemHasRussian(systemLanguages) ? [...BASE_LANGUAGES, 'ru'] : [...BASE_LANGUAGES]
}

/**
 * The language to start in: the saved choice when this system still offers it, otherwise Russian
 * on a Russian system, otherwise English.
 */
export function initialLanguage(saved: string | null, systemLanguages: readonly string[]): Lang {
  const remembered = availableLanguages(systemLanguages).find((language) => language === saved)
  if (remembered) return remembered
  return systemHasRussian(systemLanguages) ? 'ru' : DEFAULT_LANGUAGE
}

/** The next language in the toggle's cycle, wrapping around. */
export function nextLanguage(current: Lang, available: readonly Lang[]): Lang {
  const nextIndex = (available.indexOf(current) + 1) % available.length
  return available[nextIndex]
}

/** The languages the OS/browser prefers, in order; `navigator.languages` is empty in some browsers. */
export function browserLanguages(): readonly string[] {
  return navigator.languages?.length ? navigator.languages : [navigator.language]
}
