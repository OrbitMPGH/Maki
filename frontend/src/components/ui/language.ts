import { useQueryClient } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { useSaveUiSettings, useUiSettings, type UiSettings } from '../../api/hooks'
import { useLanguageChoice } from '../../i18n-context'
import type { LocaleCode } from '../../i18n'

export function useLanguageOptions(): { value: string; label: string }[] {
  const { t } = useLingui()
  const { locales } = useLanguageChoice()
  return [{ value: '', label: t`Automatic (match my browser)` }, ...locales.map((l) => ({ value: l.code, label: l.label })),]
}

export function useApplyLanguage(): ((value: string) => void) | null {
  const { data: ui } = useUiSettings()
  const save = useSaveUiSettings()
  const queryClient = useQueryClient()
  const { setLocale, followBrowser } = useLanguageChoice()
  if (!ui) return null
  return (value: string) => {
    save.mutate({ ...ui, language: value })
    queryClient.setQueryData(['settings', 'ui'], (old?: UiSettings) => old ? { ...old, language: value } : old)
    const applied = value === '' ? followBrowser() : setLocale(value as LocaleCode)
    void applied.then(() => { void queryClient.invalidateQueries() })
  }
}
