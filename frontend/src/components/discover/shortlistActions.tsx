import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { useQueryClient } from '@tanstack/react-query'
import {
  OTHER_SOURCE,
  executeRemoveFromShortlist,
  executeRestoreShortlistEntry,
  executeSaveToShortlist,
  useIsShortlisted,
  type ShortlistSource,
} from '../../api/shortlist'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'


/** Removes an entry and offers Undo, which posts the entry the server returned back to `restore`. */
export function useRemoveWithUndo() {
  const { t } = useLingui()
  const client = useQueryClient()
  return ({
    id,
    title,
    cover,
    shownAs = id,
  }: {
    id: number
    title: string
    cover?: string | null
    /** The id its row carries on the Shortlist tab, where a merged entry has two. */
    shownAs?: number
  }) => {
    const listed = `shortlist:${shownAs}`
    willLeave(listed)
    // Executed imperatively on the MutationCache rather than per-card MutationObservers: cards
    // mount by the hundred on Discover, and an unmounted row's observer callbacks would never run.
    executeRemoveFromShortlist(client, { id })
      .then((removed) => {
        if (!removed) return
        notifications.undo({
          autoClose: 8000,
          name: title,
          cover,
          did: t`Removed from your shortlist`,
          join: {
            action: 'shortlist-remove',
            did: (count) =>
              plural(count, { one: '# removed from your shortlist', other: '# removed from your shortlist' }),
          },
          onUndo: () => {
            willReturn(listed)
            return executeRestoreShortlistEntry(client, removed)
          },
        })
      })
      .catch(() => forget(listed))
  }
}

/**
 * Save or remove one title from where it is shown. `providerId` is the card's id; a merged entry
 * answers to it too, so the server finds the stored key itself.
 */
export function useShortlistToggle(
  providerId: string,
  title: string,
  source: ShortlistSource = OTHER_SOURCE,
  cover?: string | null,
) {
  const saved = useIsShortlisted(providerId)
  const client = useQueryClient()
  const removeWithUndo = useRemoveWithUndo()
  const id = Number(providerId)
  const usable = Number.isSafeInteger(id) && id > 0
  return {
    saved,
    usable,
    /** True once the server has the save. The mark itself is there at once. */
    toggle: async (): Promise<boolean> => {
      if (!usable) return false
      if (saved) {
        removeWithUndo({ id, title, cover })
        return false
      }
      // A failed save needs nothing here: it rolls its mark back in its own onError and the global
      // MutationCache toasts the reason.
      return executeSaveToShortlist(client, { id, source }).then(() => true, () => false)
    },
  }
}
