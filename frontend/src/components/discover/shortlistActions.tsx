import { Button, Group, Text } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { useQueryClient } from '@tanstack/react-query'
import {
  OTHER_SOURCE, executeRemoveFromShortlist, executeRestoreShortlistEntry, executeSaveToShortlist, useIsShortlisted, type ShortlistSource,
} from '../../api/shortlist'
import { notifications } from '../../lib/toast'

const handled = () => {}

export function useRemoveWithUndo() {
  const { t } = useLingui()
  const client = useQueryClient()
  return (id: number, title: string) => {
    executeRemoveFromShortlist(client, { id })
      .then((removed) => {
        if (!removed) return
        const toast = notifications.show({
          autoClose: 8000,
          withAction: true,
          message: (
            <Group gap="xs" wrap="wrap">
              <Text size="sm">{t`Removed ${title} from your shortlist.`}</Text>
              <Button size="xs" variant="subtle" onClick={() => { notifications.hide(toast); void executeRestoreShortlistEntry(client, removed).catch(handled) }}>
                {t`Undo`}
              </Button>
            </Group>
          ),
        })
      })
      .catch(handled)
  }
}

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
