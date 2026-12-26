import { useEffect, useState } from 'react'
import { Button, Checkbox, Group, NumberInput, Stack, Text, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { useEditChapter, useRenumberChapters } from '../api/hooks'
import { errorText } from '../api/errorText'
import type { ChapterDto } from '../api/types'
import { chapterRangeLabel } from '../format'
import { type ChapterTarget, enteredChapterLabel, numberOrNull, oneShotFor, sameChapter } from '../lib/chapterEdit'
import { notifications } from '../lib/toast'
import { ModalFooter, ModalHeading, ModalNote } from './ui/ModalShell'
import { Modal } from './ui/Modal'
import { MODAL_SIZE } from './ui/modalSizes'

/** Up to three decimals, the precision chapter numbers are stored and shown with. */
const round = (n: number) => Math.round(n * 1000) / 1000

const targetOf = (c: ChapterDto): ChapterTarget => ({
  number: c.number,
  volume: c.volume,
  title: c.title,
  isOneShot: c.isOneShot,
  language: c.language,
})

/** The server refuses to merge these: two rows numbered by hand, an unnumbered row, or a file each. */
const unmergeable = (edited: ChapterDto, target: ChapterTarget, other: ChapterDto) =>
  other.editedAt !== null ||
  target.number === null ||
  (edited.hasFile && other.hasFile && edited.filePath !== other.filePath)

const differs = (a: ChapterTarget, b: ChapterTarget) =>
  a.number !== b.number || a.volume !== b.volume || (a.title ?? '') !== (b.title ?? '')

/**
 * Sets chapter numbers and volumes by hand (issue 221). One chapter gets its number, volume and
 * title; several are numbered on from a new first number, keeping their gaps, and can get one volume,
 * which is how a source that starts again at chapter 1 each volume is put right. Sync keeps what the
 * user set.
 */
export function EditChaptersModal({
  chapters,
  seriesChapters,
  opened,
  onClose,
}: {
  /** The chapters to edit. */
  chapters: ChapterDto[]
  /** Every chapter of the series, to say which new numbers are already taken. */
  seriesChapters: ChapterDto[]
  opened: boolean
  onClose: () => void
}) {
  const { t } = useLingui()
  const edit = useEditChapter()
  const renumber = useRenumberChapters()
  const { reset: resetEdit } = edit
  const { reset: resetRenumber } = renumber
  // A failure from the last time the dialog was open is not about the chapters it opens on now.
  useEffect(() => {
    if (!opened) return
    resetEdit()
    resetRenumber()
  }, [opened, resetEdit, resetRenumber])
  const saveError = edit.error ?? renumber.error

  // Taken when the dialog opens, so the closing fade and a refetch that drops a row leave it as it was.
  const [held, setHeld] = useState<ChapterDto[]>([])
  const [wasOpen, setWasOpen] = useState(false)
  const [number, setNumber] = useState<string | number>('')
  const [volume, setVolume] = useState<string | number>('')
  const [title, setTitle] = useState('')
  const [start, setStart] = useState<string | number>('')
  const [setVolumeOn, setSetVolumeOn] = useState(false)
  const [bulkVolume, setBulkVolume] = useState<string | number>('')
  if (opened !== wasOpen) {
    setWasOpen(opened)
    if (opened) {
      const first = chapters.length === 1 ? chapters[0] : null
      setHeld(chapters)
      setNumber(first?.number ?? '')
      setVolume(first?.volume ?? '')
      setTitle(first?.title ?? '')
      setStart('')
      setSetVolumeOn(false)
      setBulkVolume('')
    }
  }

  const single = held.length === 1 ? held[0] : null
  const numbered = held
    .filter((c) => c.number !== null)
    .map((c) => c.number as number)
    .sort((a, b) => a - b)
  const unnumbered = held.filter((c) => c.number === null)
  const startAt = numberOrNull(start)
  const shiftBy = startAt === null || numbered.length === 0 ? null : round(startAt - numbered[0])
  const shifting = shiftBy !== null && shiftBy !== 0
  const bulkVolumeValue = numberOrNull(bulkVolume)

  const targets = held.map((c) => {
    const target: ChapterTarget = single
      ? { ...targetOf(c), number: numberOrNull(number), volume: numberOrNull(volume), title: title.trim() || null }
      : {
          ...targetOf(c),
          number: c.number !== null && shifting ? round(c.number + shiftBy) : c.number,
          volume: setVolumeOn ? bulkVolumeValue : c.volume,
        }
    const changed = differs(target, targetOf(c))
    if (changed) target.isOneShot = oneShotFor(target.number, target.volume, target.title)
    return { chapter: c, target, changed }
  })
  const changed = targets.filter((x) => x.changed)

  const singleTarget = single ? targets[0].target : null
  const needsTitle = singleTarget !== null && singleTarget.number === null && singleTarget.volume === null && !singleTarget.title
  const untitledLoseVolume =
    !single && setVolumeOn && bulkVolumeValue === null && unnumbered.some((c) => !c.title?.trim())
  const twoBecomeOne = targets.some(
    (x, i) => x.changed && targets.some((y, j) => j !== i && sameChapter(x.target, y.target)),
  )
  const selectedIds = new Set(held.map((c) => c.id))
  const landings = changed.map((x) => ({
    ...x,
    others: seriesChapters.filter((o) => !selectedIds.has(o.id) && sameChapter(x.target, targetOf(o))),
  }))
  const refused = landings.filter((x) => x.others.some((o) => unmergeable(x.chapter, x.target, o))).length
  const merges = landings.filter((x) => x.others.length > 0).length

  const blocked = changed.length === 0 || needsTitle || untitledLoseVolume || twoBecomeOne || refused > 0
  const pending = edit.isPending || renumber.isPending

  const preview = (() => {
    if (single || !shifting || numbered.length === 0) return null
    const first = numbered[0]
    const last = numbered[numbered.length - 1]
    const from = chapterRangeLabel(first, last)
    const to = chapterRangeLabel(round(first + shiftBy), round(last + shiftBy))
    return t`${from} becomes ${to}`
  })()

  const save = () => {
    const done = () => {
      const label = singleTarget ? enteredChapterLabel(singleTarget.number, singleTarget.volume, singleTarget.title) : ''
      notifications.show({
        color: 'var(--ok)',
        message: singleTarget
          ? t`Saved ${label}`
          : plural(changed.length, { one: 'Updated # chapter', other: 'Updated # chapters' }),
      })
      onClose()
    }
    if (single && singleTarget) {
      edit.mutate(
        { id: single.id, number: singleTarget.number, volume: singleTarget.volume, title: singleTarget.title },
        { onSuccess: done },
      )
    } else {
      renumber.mutate(
        {
          chapterIds: changed.map((x) => x.chapter.id),
          shift: shifting ? shiftBy : null,
          setVolume: setVolumeOn,
          volume: setVolumeOn ? bulkVolumeValue : null,
        },
        { onSuccess: done },
      )
    }
  }

  const mergeLabel = singleTarget ? enteredChapterLabel(singleTarget.number, singleTarget.volume, singleTarget.title) : ''

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      dirty={changed.length > 0}
      size={MODAL_SIZE.narrow}
      title={
        <ModalHeading
          title={single ? t`Edit chapter` : numbered.length > 0 ? t`Renumber chapters` : t`Set volume`}
          description={<Trans>Refreshes keep what you set here, and sources stay linked.</Trans>}
        />
      }
    >
      <form
        onSubmit={(e) => {
          e.preventDefault()
          if (!blocked && !pending) save()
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
            {needsTitle && (
              <Text size="sm" c="var(--ink-3)">
                <Trans>A chapter with no number or volume needs a title.</Trans>
              </Text>
            )}
            {!needsTitle && refused > 0 ? (
              <ModalNote>
                <Trans>{mergeLabel} is already a chapter, and this one can't be merged into it.</Trans>
              </ModalNote>
            ) : (
              !needsTitle &&
              merges > 0 && (
                <ModalNote>
                  <Trans>{mergeLabel} is already a chapter. Saving merges the two.</Trans>
                </ModalNote>
              )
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
              <Text size="sm" c="var(--ink-2)">
                {preview}
              </Text>
            )}
            {shifting && unnumbered.length > 0 && (
              <Text size="sm" c="var(--ink-3)">
                {plural(unnumbered.length, {
                  one: '# chapter has no number to move.',
                  other: '# chapters have no number to move.',
                })}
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
                description={t`Leave it empty to clear the volume.`}
                value={bulkVolume}
                onChange={setBulkVolume}
                min={0}
                allowDecimal={false}
                allowNegative={false}
              />
            )}
            {untitledLoseVolume ? (
              <ModalNote>
                <Trans>A chapter with no number or title needs a volume.</Trans>
              </ModalNote>
            ) : twoBecomeOne ? (
              <ModalNote>
                <Trans>Two of these chapters would end up as the same chapter.</Trans>
              </ModalNote>
            ) : refused > 0 ? (
              <ModalNote>
                {plural(refused, {
                  one: "# of these would land on a chapter it can't be merged into.",
                  other: "# of these would land on chapters they can't be merged into.",
                })}
              </ModalNote>
            ) : (
              merges > 0 && (
                <ModalNote>
                  {plural(merges, {
                    one: '# of these is already a chapter. Saving merges them.',
                    other: '# of these are already chapters. Saving merges them.',
                  })}
                </ModalNote>
              )
            )}
          </Stack>
        )}
        {saveError && (
          <ModalNote tone="danger" role="alert">
            {errorText(saveError)}
          </ModalNote>
        )}
        <ModalFooter
          status={single ? undefined : plural(held.length, { one: '# chapter selected', other: '# chapters selected' })}
        >
          <Button variant="default" onClick={onClose} disabled={pending}>
            <Trans>Cancel</Trans>
          </Button>
          <Button type="submit" loading={pending} disabled={blocked}>
            <Trans>Save</Trans>
          </Button>
        </ModalFooter>
      </form>
    </Modal>
  )
}
