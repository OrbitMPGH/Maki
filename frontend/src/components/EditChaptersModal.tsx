import { useEffect, useMemo, useState } from 'react'
import { Button, Checkbox, Group, Modal, NumberInput, Stack, Text, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { useEditChapter, useRenumberChapters } from '../api/hooks'
import type { ChapterDto } from '../api/types'
import { chapterLabel, chapterRangeLabel } from '../format'
import { notifications } from '../lib/toast'
import { ModalFooter, ModalHeading } from './ui/ModalShell'
import { MODAL_SIZE } from './ui/modalSizes'

const numberOrNull = (value: string | number): number | null =>
  value === '' || value === null || Number.isNaN(Number(value)) ? null : Number(value)

/** Up to three decimals, the precision chapter numbers are stored and shown with. */
const round = (n: number) => Math.round(n * 1000) / 1000

/**
 * Sets chapter numbers and volumes by hand (issue 221). One chapter gets its number, volume and
 * title; several are numbered on from a new first number, keeping their gaps, and can get one volume,
 * which is how a source that starts again at chapter 1 each volume is put right. Sync keeps what the
 * user set.
 */
export function EditChaptersModal({
  chapters,
  opened,
  onClose,
}: {
  chapters: ChapterDto[]
  opened: boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const single = chapters.length === 1 ? chapters[0] : null
  const edit = useEditChapter()
  const renumber = useRenumberChapters()

  const [number, setNumber] = useState<string | number>('')
  const [volume, setVolume] = useState<string | number>('')
  const [title, setTitle] = useState('')
  const [start, setStart] = useState<string | number>('')
  const [setVolumeOn, setSetVolumeOn] = useState(false)
  const [bulkVolume, setBulkVolume] = useState<string | number>('')

  useEffect(() => {
    if (!opened) return
    setNumber(single?.number ?? '')
    setVolume(single?.volume ?? '')
    setTitle(single?.title ?? '')
    setStart('')
    setSetVolumeOn(false)
    setBulkVolume('')
    // Seeded once per opening, so a background refetch never wipes what the user typed.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [opened])

  const numbered = useMemo(
    () => chapters.filter((c) => c.number !== null).map((c) => c.number as number).sort((a, b) => a - b),
    [chapters],
  )
  const startAt = numberOrNull(start)
  const shiftBy = startAt === null || numbered.length === 0 ? null : round(startAt - numbered[0])
  const preview = (() => {
    if (single || numbered.length === 0 || shiftBy === null || shiftBy === 0) return null
    const first = numbered[0]
    const last = numbered[numbered.length - 1]
    const from = chapterRangeLabel(first, last)
    const to = chapterRangeLabel(round(first + shiftBy), round(last + shiftBy))
    return now`${from} becomes ${to}`
  })()

  const pending = edit.isPending || renumber.isPending
  const singleNumber = numberOrNull(number)
  const singleInvalid = single !== null && singleNumber === null && numberOrNull(volume) === null && title.trim() === ''
  const bulkEmpty = !single && (shiftBy === null || shiftBy === 0) && !setVolumeOn

  const save = () => {
    const done = () => {
      notifications.show({
        color: 'var(--ok)',
        message: single
          ? now`Saved ${singleNumber !== null ? chapterLabel(singleNumber, numberOrNull(volume)) : title.trim()}`
          : plural(chapters.length, { one: 'Renumbered # chapter', other: 'Renumbered # chapters' }),
      })
      onClose()
    }
    if (single) {
      edit.mutate(
        { id: single.id, number: singleNumber, volume: numberOrNull(volume), title: title.trim() || null },
        { onSuccess: done },
      )
    } else {
      renumber.mutate(
        {
          chapterIds: chapters.map((c) => c.id),
          shift: shiftBy === 0 ? null : shiftBy,
          setVolume: setVolumeOn,
          volume: setVolumeOn ? numberOrNull(bulkVolume) : null,
        },
        { onSuccess: done },
      )
    }
  }

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.narrow}
      title={
        <ModalHeading
          title={single ? t`Edit chapter` : t`Renumber chapters`}
          description={
            single ? (
              <Trans>Refreshes keep what you set here. A source that numbers this chapter differently stays linked.</Trans>
            ) : (
              <Trans>Refreshes keep what you set here. Sources that number these chapters differently stay linked.</Trans>
            )
          }
        />
      }
    >
      <form
        onSubmit={(e) => {
          e.preventDefault()
          if (!singleInvalid && !bulkEmpty) save()
        }}
      >
        {single ? (
          <Stack gap="sm">
            <Group grow align="flex-start">
              <NumberInput
                label={t`Chapter`}
                value={number}
                onChange={setNumber}
                min={0}
                decimalScale={3}
                allowNegative={false}
                data-autofocus
              />
              <NumberInput
                label={t`Volume`}
                value={volume}
                onChange={setVolume}
                min={0}
                allowDecimal={false}
                allowNegative={false}
              />
            </Group>
            <TextInput label={t`Title`} value={title} onChange={(e) => setTitle(e.currentTarget.value)} />
            {singleInvalid && (
              <Text size="sm" c="var(--warn)">
                <Trans>A chapter with no number or volume needs a title.</Trans>
              </Text>
            )}
          </Stack>
        ) : (
          <Stack gap="sm">
            {numbered.length > 0 && (
              <NumberInput
                label={t`Start numbering at`}
                value={start}
                onChange={setStart}
                min={0}
                decimalScale={3}
                allowNegative={false}
                data-autofocus
              />
            )}
            {preview && (
              <Text size="sm" c="var(--ink-2)" className="tnum">
                {preview}
              </Text>
            )}
            <Checkbox
              label={t`Set the volume`}
              checked={setVolumeOn}
              onChange={(e) => setSetVolumeOn(e.currentTarget.checked)}
            />
            {setVolumeOn && (
              <NumberInput
                label={t`Volume`}
                placeholder={t`None`}
                value={bulkVolume}
                onChange={setBulkVolume}
                min={0}
                allowDecimal={false}
                allowNegative={false}
              />
            )}
          </Stack>
        )}
        <ModalFooter
          status={single ? undefined : plural(chapters.length, { one: '# chapter selected', other: '# chapters selected' })}
        >
          <Button variant="default" onClick={onClose} disabled={pending}>
            <Trans>Cancel</Trans>
          </Button>
          <Button type="submit" loading={pending} disabled={singleInvalid || bulkEmpty}>
            <Trans>Save</Trans>
          </Button>
        </ModalFooter>
      </form>
    </Modal>
  )
}
