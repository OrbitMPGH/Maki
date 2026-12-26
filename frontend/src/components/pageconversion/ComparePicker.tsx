import { useMemo, useState } from 'react'
import { fuzzyFilter, titleIndex } from '../../lib/fuzzySearch'
import { Button, Group, NumberInput, Stack, Text } from '@mantine/core'
import { Callout } from '../ui/Callout'
import { Modal } from '../ui/Modal'
import { DelayedLoader } from '../ui/DelayedLoader'
import { EmptyState } from '../ui/EmptyState'
import { ListState, SkeletonRows } from '../ui/ListState'
import { SearchInput } from '../ui/SearchInput'
import { IconArrowLeft } from '../../lib/icons'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useChapters, useSeries } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import { usePageConversionSample, type PageConversionSample } from '../../api/pageConversion'
import { chapterLabel } from '../series/chapterTable'
import { MODAL_SIZE } from '../ui/modalSizes'
import { ModalFooter, ModalHeading } from '../ui/ModalShell'

const MAX_SERIES_ROWS = 40

interface PickedFile {
  fileId: number
  label: string
}

/**
 * Chooses a page to compare when the three suggestions do not show what the admin cares about:
 * a series, then one of its chapters that has a file, then a page number inside that file.
 */
export function ComparePicker({
  opened,
  onClose,
  onPick,
}: {
  opened: boolean
  onClose: () => void
  onPick: (sample: PageConversionSample) => void
}) {
  const { t } = useLingui()
  const [series, setSeries] = useState<SeriesDto | null>(null)
  const [file, setFile] = useState<PickedFile | null>(null)

  const close = () => {
    setSeries(null)
    setFile(null)
    onClose()
  }

  return (
    <Modal opened={opened} onClose={close} title={<ModalHeading title={t`Pick another page`} />} size={MODAL_SIZE.default} centered>
      {!series && <SeriesStage onPick={setSeries} />}
      {series && !file && <ChapterStage series={series} onBack={() => setSeries(null)} onPick={setFile} />}
      {series && file && (
        <PageStage
          file={file}
          onBack={() => setFile(null)}
          onCancel={close}
          onPick={(sample) => {
            onPick(sample)
            close()
          }}
        />
      )}
    </Modal>
  )
}

function SeriesStage({ onPick }: { onPick: (series: SeriesDto) => void }) {
  const { t } = useLingui()
  const seriesQuery = useSeries()
  const { data: all } = seriesQuery
  const [query, setQuery] = useState('')

  const titlesOf = useMemo(() => titleIndex(all ?? [], (s) => [s.displayTitle, s.title]), [all])
  const rows = useMemo(() => {
    const sorted = [...(all ?? [])].sort((a, b) => a.sortTitle.localeCompare(b.sortTitle))
    return fuzzyFilter(sorted, query, titlesOf)
  }, [all, query, titlesOf])

  return (
    <Stack gap="sm">
      <SearchInput
        autoFocus
        data-autofocus
        aria-label={t`Search your series`}
        placeholder={t`Search your series`}
        value={query}
        onClear={() => setQuery('')}
        onChange={(event) => setQuery(event.currentTarget.value)}
      />
      <ListState
        query={seriesQuery}
        count={rows.length}
        skeleton={<SkeletonRows rows={4} height={36} gap={2} />}
        errorTitle={t`Couldn't load your series`}
        empty={
          query.trim() ? (
            <EmptyState
              compact
              framed
              mood="asking"
              title={t`No series match that search`}
              actionLabel={t`Clear search`}
              onAction={() => setQuery('')}
            />
          ) : (
            <EmptyState compact framed mood="asleep" title={t`No series yet`} />
          )
        }
      >
        <div className="pc-pick-list">
          <Stack gap={2}>
            {rows.slice(0, MAX_SERIES_ROWS).map((s) => (
              <Button key={s.id} variant="subtle" color="var(--neutral)" justify="flex-start" onClick={() => onPick(s)}>
                {s.displayTitle}
              </Button>
            ))}
          </Stack>
        </div>
      </ListState>
      {rows.length > MAX_SERIES_ROWS && (
        <Text size="xs" c="var(--ink-3)">
          <Trans>Showing the first {MAX_SERIES_ROWS}. Type more of the title to narrow it down.</Trans>
        </Text>
      )}
    </Stack>
  )
}

function ChapterStage({
  series,
  onBack,
  onPick,
}: {
  series: SeriesDto
  onBack: () => void
  onPick: (file: PickedFile) => void
}) {
  const { t } = useLingui()
  const chaptersQuery = useChapters(series.id)
  const { data: chapters } = chaptersQuery

  const files = useMemo(() => {
    const byFile = new Map<number, { file: PickedFile; pages: number | null; format: string | null; number: number }>()
    for (const c of chapters ?? []) {
      const q = c.fileQuality
      if (!c.hasFile || !q || q.imageFormat === 'pdf' || byFile.has(q.fileId)) continue
      byFile.set(q.fileId, {
        file: { fileId: q.fileId, label: chapterLabel(c) },
        pages: q.pageCount,
        format: q.imageFormat,
        number: c.number ?? c.volume ?? 0,
      })
    }
    return [...byFile.values()].sort((a, b) => a.number - b.number)
  }, [chapters])

  return (
    <Stack gap="sm">
      <Group gap="xs" wrap="nowrap">
        <Button variant="subtle" color="var(--neutral)" size="xs" leftSection={<IconArrowLeft size={16} />} onClick={onBack}>
          <Trans>Back</Trans>
        </Button>
        <Text fw={600} truncate="end">
          {series.displayTitle}
        </Text>
      </Group>
      <ListState
        query={chaptersQuery}
        count={files.length}
        skeleton={<SkeletonRows rows={4} height={36} gap={2} />}
        errorTitle={t`Couldn't load this series' chapters`}
        empty={<EmptyState compact framed mood="asleep" title={t`This series has no chapter files to compare`} />}
      >
        <div className="pc-pick-list">
          <Stack gap={2}>
            {files.map(({ file, pages, format }) => (
              <Button
                key={file.fileId}
                variant="subtle"
                color="var(--neutral)"
                justify="space-between"
                fullWidth
                onClick={() => onPick(file)}
                rightSection={
                  <Text size="xs" c="var(--ink-3)">
                    <FileMeta pages={pages} format={format} />
                  </Text>
                }
              >
                {file.label}
              </Button>
            ))}
          </Stack>
        </div>
      </ListState>
    </Stack>
  )
}

function FileMeta({ pages, format }: { pages: number | null; format: string | null }) {
  const name = format?.toUpperCase() ?? ''
  if (pages === null) return format ? <Trans>Not measured yet, {name}</Trans> : <Trans>Not measured yet</Trans>
  if (!format) return <Plural value={pages} one="# page" other="# pages" />
  return <Plural value={pages} one={`# page, ${name}`} other={`# pages, ${name}`} />
}

function PageStage({
  file,
  onBack,
  onCancel,
  onPick,
}: {
  file: PickedFile
  onBack: () => void
  onCancel: () => void
  onPick: (sample: PageConversionSample) => void
}) {
  const { t } = useLingui()
  const { data: sample, isLoading, isError } = usePageConversionSample(file.fileId)
  const [typed, setTyped] = useState<number | string>('')
  const suggested = sample ? sample.page + 1 : 1
  const pageNumber = typeof typed === 'number' ? typed : suggested
  const pageCount = sample?.pageCount ?? 1
  const valid = pageNumber >= 1 && pageNumber <= pageCount

  return (
    <Stack gap="sm">
      <Group gap="xs" wrap="nowrap">
        <Button variant="subtle" color="var(--neutral)" size="xs" leftSection={<IconArrowLeft size={16} />} onClick={onBack}>
          <Trans>Back</Trans>
        </Button>
        <Text fw={600} truncate="end">
          {file.label}
        </Text>
      </Group>
      {isLoading && <DelayedLoader py={16} size="sm" />}
      {isError && (
        <Callout tone="danger" role="alert">
          <Trans>Maki can only preview pages from CBZ and ZIP files, and could not open this one.</Trans>
        </Callout>
      )}
      {sample && (
        <>
          <NumberInput
            label={t`Page`}
            description={t`Pages 1 to ${pageCount}. The suggested page is ${suggested}, from the middle of the file.`}
            min={1}
            max={pageCount}
            allowDecimal={false}
            clampBehavior="strict"
            placeholder={String(suggested)}
            value={typed}
            onChange={setTyped}
          />
          <ModalFooter>
            <Button variant="default" onClick={onCancel}>
              <Trans>Cancel</Trans>
            </Button>
            <Button disabled={!valid} onClick={() => onPick({ ...sample, page: pageNumber - 1, reason: 'custom' })}>
              <Trans>Compare this page</Trans>
            </Button>
          </ModalFooter>
        </>
      )}
    </Stack>
  )
}
