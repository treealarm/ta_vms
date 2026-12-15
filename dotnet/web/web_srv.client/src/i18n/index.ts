import dayjs from 'dayjs'
import 'dayjs/locale/de'
import 'dayjs/locale/es'
import 'dayjs/locale/ru'
import 'dayjs/locale/zh-cn'
import i18n from 'i18next'
import { initReactI18next } from 'react-i18next'
import { browserLanguages, DAYJS_LOCALES, initialLanguage, type Lang } from './languages'
import de from './locales/de/translation.json'
import en from './locales/en/translation.json'
import es from './locales/es/translation.json'
import ru from './locales/ru/translation.json'
import zh from './locales/zh/translation.json'

const initial = initialLanguage(localStorage.getItem('lang'), browserLanguages())

// The MUI date pickers format through the global dayjs locale, not through i18next, so it has to
// move together with the interface language (see applyLanguage).
dayjs.locale(DAYJS_LOCALES[initial])

void i18n.use(initReactI18next).init({
  lng: initial,
  fallbackLng: 'en',
  resources: {
    en: { translation: en },
    es: { translation: es },
    ru: { translation: ru },
    de: { translation: de },
    zh: { translation: zh },
  },
  interpolation: {
    escapeValue: false,
  },
})

/**
 * Switches the language everywhere it shows: the translations, the date pickers and the saved
 * choice the next visit starts from.
 */
export function applyLanguage(language: Lang): void {
  void i18n.changeLanguage(language)
  dayjs.locale(DAYJS_LOCALES[language])
  localStorage.setItem('lang', language)
}

export default i18n
