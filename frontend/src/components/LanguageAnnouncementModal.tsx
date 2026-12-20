import { Hint } from '@/components/ui/Text'
import { useEffect, useState } from 'react'
import { Button, Select } from '@mantine/core'
import { ModalFooter } from './ui/ModalShell'
import { Trans, useLingui } from '@lingui/react/macro'
import { useAnnouncements, useSeenLanguageAnnouncement, useUiSettings } from '@/api/hooks'
import { useApplyLanguage, useLanguageOptions } from './ui/language'
import { MODAL_SIZE } from './ui/modalSizes'
import { FormModal } from './FormModal'

export default function LanguageAnnouncementModal() {
  const { t } = useLingui()
  const { data: announcements } = useAnnouncements()
  const { data: ui } = useUiSettings()
  const seen = useSeenLanguageAnnouncement()
  const options = useLanguageOptions()
  const apply = useApplyLanguage()
  const [open, setOpen] = useState(false)
  const [decided, setDecided] = useState(false)
  useEffect(() => {
    if (decided || !announcements) return
    setDecided(true)
    setOpen(announcements.language)
  }, [announcements, decided])
  const [choice, setChoice] = useState<string | null>(null)
  const close = () => { setOpen(false); seen.mutate() }
  const languageCount = options.length - 1
  return (
    <FormModal opened={open} onClose={close} size={MODAL_SIZE.narrow} title={t`Maki speaks your language`} description={
            <Trans>
              Maki is now translated into {languageCount} languages. You can change the language any time under
              Settings, Language.
            </Trans>
          } gap="lg">
      <Select
          label={t`Language`}
          data={options}
          value={choice ?? ui?.language ?? ''}
          onChange={(value) => {
            if (value === null) return
            setChoice(value)
            apply?.(value)
          }}
          disabled={!apply}
          allowDeselect={false}
          comboboxProps={{ withinPortal: true }}
        />
        <Hint>
          <Trans>
            Translations other than English are machine-made and being corrected over time; anything
            still untranslated falls back to English.
          </Trans>
        </Hint>
        <ModalFooter><Button onClick={close}><Trans>Done</Trans></Button></ModalFooter>
    </FormModal>
  )
}
