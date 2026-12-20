import { onVal } from '@/lib/events'
import { DefBtn } from '@/components/ui/Text'
import { Button, Group, NumberInput, Stack, Text, Textarea } from '@mantine/core'
import { IconSend } from '@/lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import type { FormEvent } from 'react'
import { ModalFooter } from './ui/ModalShell'

export function RequestForm({ chapterStart, chapterEnd, note, onChapterStart, onChapterEnd, onNote, onSubmit, pending, label, dense = false, onCancel }:  {
  chapterStart: number | ''; chapterEnd: number | ''; note: string; onChapterStart: (value: number | '') => void;
  onChapterEnd: (value: number | '') => void; onNote: (value: string) => void; onSubmit: () => void; pending: boolean; label?: string;
  dense?: boolean; onCancel?: () => void;
}) {
  const { t } = useLingui()
  const buttonLabel = label ?? t`Request series`
  const backwards = chapterStart !== '' && chapterEnd !== '' && chapterEnd < chapterStart
  return (
    <Stack
      component="form" gap="xs" mt="xs"
      onSubmit={(e: FormEvent) => {
        e.preventDefault()
        if (!backwards) onSubmit()
      }}
    >
      <Text size="xs" c="var(--ink-3)"><Text span size="xs" fw={600}><Trans>Chapters</Trans></Text>{' '}<Trans>Leave blank for all.</Trans></Text>
      <Group gap="sm" align="flex-end" className="requests-form-range">
        <NumberInput
          className={dense ? undefined : 'requests-form-field'} label={t`From`} placeholder="1" value={chapterStart}
          onChange={(v) => onChapterStart(typeof v === 'number' ? v : '')} min={0} step={1} decimalScale={3} size="sm" style={dense ? { flex: 1, minWidth: 0 } : undefined}
        />
        <NumberInput
          className={dense ? undefined : 'requests-form-field'} label={t`To`} placeholder={t`latest`} value={chapterEnd} error={backwards ? t`Must be at least From` : undefined}
          onChange={(v) => onChapterEnd(typeof v === 'number' ? v : '')} min={0} step={1} decimalScale={3} size="sm" style={dense ? { flex: 1, minWidth: 0 } : undefined}
        />
      </Group>
      <Textarea
        label={t`Note (optional)`} placeholder={t`Anything the admin should know`} value={note}
        onChange={onVal(onNote)} maxLength={1000} autosize minRows={2} maxRows={4}
      />
      {onCancel ? (
        <ModalFooter>
          <DefBtn onClick={onCancel}><Trans>Cancel</Trans></DefBtn>
          <Button type="submit" leftSection={<IconSend />} loading={pending} disabled={backwards}> {buttonLabel} </Button>
        </ModalFooter>
      ) : (<Group grow={dense}><Button type="submit" leftSection={<IconSend />} loading={pending} disabled={backwards}> {buttonLabel} </Button></Group>)}
    </Stack>
  )
}
