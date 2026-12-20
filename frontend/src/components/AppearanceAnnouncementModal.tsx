import { useEffect, useState } from 'react'
import { Button } from '@mantine/core'
import { ModalFooter } from './ui/ModalShell'
import { Trans, useLingui } from '@lingui/react/macro'
import { useAnnouncements, useSeenAppearanceAnnouncement } from '../api/hooks'
import { useThemeChoice } from '../theme-context'
import { AppearancePicker } from './AppearancePicker'
import { MODAL_SIZE } from './ui/modalSizes'
import { FormModal } from './FormModal'

export default function AppearanceAnnouncementModal() {
  const { t } = useLingui()
  const { data: announcements } = useAnnouncements()
  const seen = useSeenAppearanceAnnouncement()
  const { background, setBackground } = useThemeChoice()
  const [open, setOpen] = useState(false)
  const [decided, setDecided] = useState(false)
  useEffect(() => {
    if (decided || !announcements || announcements.language) return
    setDecided(true)
    setOpen(announcements.appearance)
    if (announcements.appearance && background === 'night') setBackground('tinted')
  }, [announcements, decided, background, setBackground])
  const close = () => { setOpen(false); seen.mutate() }
  return (
    <FormModal opened={open} onClose={close} size={MODAL_SIZE.default} title={t`More ways to make Maki yours`} description={
            <Trans>
              Background and accent colour are now picked separately. Tinted black is the new default;
              pick Night to keep the old look. Both are under Settings, Appearance.
            </Trans>
          } gap="lg">
      <AppearancePicker backgroundHints={{ tinted: { label: t`New default` }, night: { label: t`Previous default`, muted: true }, }} />
        <ModalFooter><Button onClick={close}><Trans>Done</Trans></Button></ModalFooter>
    </FormModal>
  )
}
