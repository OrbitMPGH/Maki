import { Button, Group, NumberInput, Stack, Text, Textarea } from '@mantine/core'
import { IconSend } from '../lib/icons'
import { Trans, useLingui } from '@lingui/react/macro'
import type { FormEvent } from 'react'
import { ModalFooter } from './ui/ModalShell'

/**
 * The chapter range + note a request carries, and its submit button.
 *
 * Both bounds are optional and both blank means "everything", which is what almost every request
 * is. They are drawn as plain optional inputs rather than behind an "only some chapters" toggle so
 * that the common case costs no clicks and the uncommon one costs no discovery.
 *
 * Controlled from outside because the two callers keep the values for different reasons: the detail
 * modal resets them when a different card opens it, the series page when the modal closes.
 */
export function RequestForm({
  chapterStart,
  chapterEnd,
  note,
  onChapterStart,
  onChapterEnd,
  onNote,
  onSubmit,
  pending,
  label,
  dense = false,
  onCancel,
}: {
  chapterStart: number | ''
  chapterEnd: number | ''
  note: string
  onChapterStart: (value: number | '') => void
  onChapterEnd: (value: number | '') => void
  onNote: (value: string) => void
  onSubmit: () => void
  pending: boolean
  label?: string
  /**
   * Fit a column rather than a page: the two bounds share whatever width there is and the button
   * spans it. The detail modal draws this in a ~215px rail, where two fixed 120px inputs and their
   * gap overflow it.
   */
  dense?: boolean
  /** Drawn in a modal: Cancel and the submit button go in the modal's footer. */
  onCancel?: () => void
}) {
  const { t } = useLingui()
  const buttonLabel = label ?? t`Request series`
  const backwards = chapterStart !== '' && chapterEnd !== '' && chapterEnd < chapterStart

  return (
    <Stack
      component="form"
      gap="xs"
      mt="xs"
      onSubmit={(e: FormEvent) => {
        e.preventDefault()
        if (!backwards) onSubmit()
      }}
    >
      <Text size="xs" c="var(--ink-3)">
        <Text span size="xs" fw={600}>
          <Trans>Chapters</Trans>
        </Text>{' '}
        <Trans>Leave blank for all.</Trans>
      </Text>
      <Group gap="sm" align="flex-end" className="requests-form-range">
        <NumberInput
          className={dense ? undefined : 'requests-form-field'}
          label={t`From`}
          placeholder="1"
          value={chapterStart}
          onChange={(v) => onChapterStart(typeof v === 'number' ? v : '')}
          min={0}
          // Chapter numbers are genuinely fractional (12.5 specials), so no step rounding.
          step={1}
          decimalScale={3}
          size="sm"
          style={dense ? { flex: 1, minWidth: 0 } : undefined}
        />
        <NumberInput
          className={dense ? undefined : 'requests-form-field'}
          label={t`To`}
          placeholder={t`latest`}
          value={chapterEnd}
          error={backwards ? t`Must be at least From` : undefined}
          onChange={(v) => onChapterEnd(typeof v === 'number' ? v : '')}
          min={0}
          step={1}
          decimalScale={3}
          size="sm"
          style={dense ? { flex: 1, minWidth: 0 } : undefined}
        />
      </Group>
      <Textarea
        label={t`Note (optional)`}
        placeholder={t`Anything the admin should know`}
        value={note}
        onChange={(e) => onNote(e.currentTarget.value)}
        // The server refuses a longer note (error.requests.noteTooLong).
        maxLength={1000}
        autosize
        minRows={2}
        maxRows={4}
      />
      {onCancel ? (
        <ModalFooter>
          <Button variant="default" onClick={onCancel}>
            <Trans>Cancel</Trans>
          </Button>
          <Button type="submit" leftSection={<IconSend size={16} />} loading={pending} disabled={backwards}>
            {buttonLabel}
          </Button>
        </ModalFooter>
      ) : (
        <Group grow={dense}>
          <Button type="submit" leftSection={<IconSend size={16} />} loading={pending} disabled={backwards}>
            {buttonLabel}
          </Button>
        </Group>
      )}
    </Stack>
  )
}
