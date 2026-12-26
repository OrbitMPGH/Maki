import { useQueryClient } from '@tanstack/react-query'
import { useLingui } from '@lingui/react/macro'
import { useSaveUiSettings, useUiSettings, type UiSettings } from '../../api/hooks'
import { useLanguageChoice } from '../../i18n-context'
import type { LocaleCode } from '../../i18n'

/**
 * The picker's options: every shipped language by its endonym, plus the empty value that means
 * "follow the browser". "" is a real choice rather than a null, it deletes the stored row.
 *
 * A hook rather than a table, because only the first entry is translated and a module-scope
 * constant would freeze it in whatever language was active when the module first evaluated.
 */
export function useLanguageOptions(): { value: string; label: string }[] {
  const { t } = useLingui()
  const { locales } = useLanguageChoice()
  return [
    { value: '', label: t`Automatic (match my browser)` },
    ...locales.map((l) => ({ value: l.code, label: l.label })),
  ]
}

/**
 * Applies a language choice: saves it, activates it, and throws away everything the server already
 * rendered in the old one. When the save fails, the previous language comes back.
 *
 * Shared by the Language card in settings and the one-off announcement modal. Every step below is
 * load-bearing and none of them is obvious, which is reason enough not to have two copies.
 *
 * Returns null while the settings are still loading. The promise is the save's; a caller may drop
 * it. `silent` is for one that says itself why the save failed.
 */
export function useApplyLanguage({ silent = false }: { silent?: boolean } = {}):
  | ((value: string) => Promise<unknown>)
  | null {
  const { data: ui } = useUiSettings()
  const { mutateAsync } = useSaveUiSettings({ silent })
  const queryClient = useQueryClient()
  const { setLocale, followBrowser } = useLanguageChoice()

  if (!ui) return null

  const previous = ui.language
  const activate = (value: string) => (value === '' ? followBrowser() : setLocale(value as LocaleCode))
  const writeCache = (value: string) =>
    queryClient.setQueryData(['settings', 'ui'], (old?: UiSettings) => (old ? { ...old, language: value } : old))

  return (value: string) => {
    const saved = mutateAsync({ language: value })

    // The save writes the choice into the cache too, but a moment later. Without this,
    // `useLanguageSync` can wake up in that moment, see the activated locale disagree with a stale
    // `ui.language`, and put the old language back along with its stored copy. Picking Automatic is
    // where that hurts: the blank value that eventually arrives is ignored by design, so the undo
    // is permanent.
    writeCache(value)

    // Activate straight away rather than waiting for the settings query to come back, so the UI
    // changes on the click. `LanguageSync` would eventually do it, but a visible delay on a
    // language picker reads as the setting not having worked.
    const applied = activate(value)
    const kept = saved.catch(async () => {
      writeCache(previous)
      await activate(previous)
    })
    // Not before the save has landed: a refetch that overtakes it brings the old language back.
    void Promise.allSettled([applied, kept]).then(() => {
      // Error messages, notification bodies and queue labels are all rendered server-side, so they
      // sit in the query cache in the language they were fetched in. Invalidating one key is not
      // enough; almost every payload carries some. Invalidate rather than clear: clear() tears down
      // every Query instance, including the one AuthProvider's useMe observer is attached to, and
      // nothing re-renders AuthProvider after a language change, so a later sign-out or 401 wrote
      // null into a Query nobody watched and the app stayed on screen as if signed in.
      void queryClient.invalidateQueries()
    })
    return saved
  }
}
