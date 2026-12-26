import { Button, Stack } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useSetSoFarSync } from '../api/hooks'
import { closeSoFarSyncAsk, useSoFarSyncAsk } from '../lib/soFarSyncAsk'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { Modal } from './ui/Modal'
import { MODAL_SIZE } from './ui/modalSizes'

/**
 * The one-time question after a reader's first "so far" score with a rating-syncing tracker signed in:
 * should those scores go to the tracker as well? Either answer is stored per tracker, which is what
 * stops the question coming back; closing the dialog stores nothing.
 */
export function SoFarSyncAskDialog() {
  const ask = useSoFarSyncAsk()
  const save = useSetSoFarSync()
  const { t, i18n } = useLingui()

  const trackers = ask ? new Intl.ListFormat(i18n.locale, { type: 'conjunction' }).format(ask.trackers.map((x) => x.label)) : ''
  const answer = (enabled: boolean) => {
    if (!ask) return
    save.mutate(
      { services: ask.trackers.map((x) => x.service), enabled, seriesId: ask.seriesId },
      // A failed save stays open: the error toasts, and closing would read as an answer nothing stored.
      { onSuccess: () => closeSoFarSyncAsk(true) },
    )
  }

  return (
    <Modal
      opened={ask != null}
      onClose={() => closeSoFarSyncAsk(false)}
      size={MODAL_SIZE.narrow}
      // Asked after a score saved at the end of a chapter too, where the reader sits above Mantine's modals.
      zIndex="var(--reader-overlay-z-index)"
      title={
        <ModalHeading
          title={t`Send "so far" scores to ${trackers} too?`}
          description={
            <Trans>
              Right now a "so far" score stays in Maki, and only your final rating goes to your trackers. You can
              change this for each tracker in Settings.
            </Trans>
          }
        />
      }
    >
      <Stack gap="sm">
        <ModalFooter>
          <Button variant="default" disabled={save.isPending} onClick={() => answer(false)}>
            <Trans>Keep them in Maki</Trans>
          </Button>
          <Button loading={save.isPending} onClick={() => answer(true)}>
            <Trans>Send them</Trans>
          </Button>
        </ModalFooter>
      </Stack>
    </Modal>
  )
}
