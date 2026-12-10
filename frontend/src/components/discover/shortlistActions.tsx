import { Button, Group, Text } from '@mantine/core'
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
import { notifications } from '../../lib/toast'

// A failed save, remove or Undo needs nothing here: each rolls its optimistic mark back in its own
// onError and the global MutationCache toasts the reason. The catches only stop an unhandled rejection.
const handled = () => {}

/** Removes an entry and offers Undo, which posts the entry the server returned back to `restore`. */
export function useRemoveWithUndo() {
  const { t } = useLingui()
  const client = useQueryClient()
  return (id: number, title: string) => {
    // Executed imperatively on the MutationCache rather than per-card MutationObservers: cards
    // mount by the hundred on Discover, and an unmounted row's observer callbacks would never run.
    executeRemoveFromShortlist(client, { id })
      .then((removed) => {
        if (!removed) return
        const toast = notifications.show({
          autoClose: 8000,
          withAction: true,
          message: (
            <Group gap="xs" wrap="wrap">
              <Text size="sm">{t`Removed ${title} from your shortlist.`}</Text>
              <Button
                size="xs"
                variant="subtle"
                onClick={() => {
                  notifications.hide(toast)
                  void executeRestoreShortlistEntry(client, removed).catch(handled)
                }}
              >
                {t`Undo`}
              </Button>
            </Group>
          ),
        })
      })
      .catch(handled)
  }
}

/**
 * Save or remove one title from where it is shown. `providerId` is the card's id; a merged entry
 * answers to it too, so the server finds the stored key itself.
 */
export function useShortlistToggle(providerId: string, title: string, source: ShortlistSource = OTHER_SOURCE) {
  const saved = useIsShortlisted(providerId)
  const client = useQueryClient()
  const removeWithUndo = useRemoveWithUndo()
  const id = Number(providerId)
  const usable = Number.isSafeInteger(id) && id > 0
  return {
    saved,
    usable,
    toggle: () => {
      if (!usable) return
      if (saved) removeWithUndo(id, title)
      else void executeSaveToShortlist(client, { id, source }).catch(handled)
    },
  }
}
