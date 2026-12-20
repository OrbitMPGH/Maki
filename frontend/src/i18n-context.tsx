import { createContext, useCallback, useContext, useEffect, useMemo, useState } from 'react'
import { I18nProvider, useLingui } from '@lingui/react'
import type { MessageDescriptor } from '@lingui/core'
import {
  DEFAULT_LOCALE, SUPPORTED_LOCALES, browserLocale, clearStoredLocale, i18n, loadLocale, matchLocale, storeLocale, type LocaleCode,
} from './i18n'
interface I18nContextValue {
  locale: LocaleCode; setLocale: (locale: LocaleCode) => Promise<void>; followBrowser: () => Promise<void>; locales: typeof SUPPORTED_LOCALES;
}
const I18nChoiceContext = createContext<I18nContextValue | null>(null)

export function useLanguageChoice(): I18nContextValue {
  const ctx = useContext(I18nChoiceContext)
  if (!ctx) throw new Error('useLanguageChoice must be used within AppI18nProvider')
  return ctx
}

export function AppI18nProvider({ children }: { children: React.ReactNode }) {
  const [locale, setLocaleState] = useState<LocaleCode>(() => (i18n.locale as LocaleCode) || DEFAULT_LOCALE)
  const setLocale = useCallback(async (next: LocaleCode) => {
    if (next === i18n.locale) return
    await loadLocale(next)
    storeLocale(next)
    setLocaleState(next)
  }, [])
  const followBrowser = useCallback(async () => {
    clearStoredLocale()
    const next = browserLocale()
    if (next === i18n.locale) return
    await loadLocale(next)
    setLocaleState(next)
  }, [])
  useEffect(() => { document.documentElement.lang = locale; document.documentElement.dir = 'ltr' }, [locale])
  const value = useMemo(() => ({ locale, setLocale, followBrowser, locales: SUPPORTED_LOCALES }), [locale, setLocale, followBrowser])
  return <I18nChoiceContext.Provider value={value}> <I18nProvider i18n={i18n}>{children}</I18nProvider> </I18nChoiceContext.Provider>
}

export function useLanguageSync(serverLanguage: string | undefined): void {
  const { locale, setLocale } = useLanguageChoice()
  useEffect(() => {
    if (!serverLanguage) return
    const wanted = matchLocale(serverLanguage)
    if (!wanted || wanted === locale) return
    setLocale(wanted).catch((err) => console.error('Failed to switch language', err))
  }, [serverLanguage, locale, setLocale])
}

export function useLabel(): (label: string | MessageDescriptor) => string {
  const { _ } = useLingui()
  return useCallback((label) => (typeof label === 'string' ? label : _(label)), [_])
}
