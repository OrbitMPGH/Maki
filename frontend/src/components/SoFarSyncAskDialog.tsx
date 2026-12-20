import { DefBtn } from '@/components/ui/Text'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useSetSoFarSync } from '@/api/hooks'
import { closeSoFarSyncAsk, useSoFarSyncAsk } from '@/lib/soFarSyncAsk'
import { ModalFooter } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'
import { FormModal } from './FormModal'

export function SoFarSyncAskDialog() {
  const ask = useSoFarSyncAsk()
  const save = useSetSoFarSync()
  const { t, i18n } = useLingui()
  const trackers = ask ? new Intl.ListFormat(i18n.locale, { type: 'conjunction' }).format(ask.trackers.map((x) => x.label)) : ''
  const answer = (enabled: boolean) => {
    if (!ask) return
    save.mutate({ services: ask.trackers.map((x) => x.service), enabled, seriesId: ask.seriesId }, { onSuccess: () => closeSoFarSyncAsk(true) })
  }
  return (
    <FormModal opened={ask != null} onClose={() => closeSoFarSyncAsk(false)} size={MODAL_SIZE.narrow} zIndex="var(--reader-overlay-z-index)" title={t`Send "so far" scores to ${trackers} too?`} description={
            <Trans>
              Right now a "so far" score stays in Maki, and only your final rating goes to your trackers. You can
              change this for each tracker in Settings.
            </Trans>
          }>
      <ModalFooter>
          <DefBtn disabled={save.isPending} onClick={() => answer(false)}><Trans>Keep them in Maki</Trans></DefBtn>
          <Button loading={save.isPending} onClick={() => answer(true)}><Trans>Send them</Trans></Button>
        </ModalFooter>
    </FormModal>
  )
}
