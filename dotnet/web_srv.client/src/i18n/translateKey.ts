import type { TFunction } from 'i18next'

/**
 * A manifest's title_key, translated when the locale has it. A key the build does not know shows
 * the readable fallback — the kind's or the command's own name — never the raw "a.b.c".
 */
export function translateKey(
  t: TFunction,
  key: string | null | undefined,
  fallback: string,
): string {
  if (!key) return fallback
  const translated = t(key, { defaultValue: fallback })
  return translated === key ? fallback : translated
}
