import { useEffect, useId, useMemo, useRef, useState } from 'react'
import { Badge, Button, Checkbox, Group, NumberInput, ScrollArea, Stack, Text, TextInput, Skeleton, UnstyledButton } from '@mantine/core'
import { SearchInput } from './ui/SearchInput'
import { IconCheck, IconFileZip, IconPlus } from '../lib/icons'
import { Panel } from './ui/Panel'
import { EmptyState } from './ui/EmptyState'
import { ListError, listState } from './ui/ListState'
import { okToast } from '../lib/toast'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural, t as now } from '@lingui/core/macro'
import { chapterLabel as houseChapterLabel, serverChapterLabel } from '../format'
import { enteredChapterLabel, numberOrNull } from '../lib/chapterEdit'
import { useAddChapter, useChapters, useLinkChapters, useUnlinkChapters } from '../api/hooks'
import type { ChapterDto, SeriesFileDto } from '../api/types'
import { displayChapterTitle } from '../lib/chapterTitle'
import { MODAL_SIZE } from './ui/modalSizes'
import { MonoValue } from './ui/MonoValue'
import { FormModal } from './FormModal'

function chapterLabel(c: ChapterDto): string {
  if (!c.isOneShot && c.number === null && c.volume !== null) return serverChapterLabel(`Vol.${c.volume}`)
  if (c.isOneShot || c.number === null) return c.title ?? now`One-shot`
  return houseChapterLabel(c.number, c.volume)
}

function parsedPart(file: SeriesFileDto, marker: 'Ch' | 'Vol'): number | '' {
  const match = new RegExp(`^${marker}\\.([\\d.]+)$`).exec(file.parsedLabel ?? '')
  return match ? Number(match[1]) : ''
}

function AddChapterForm({ id, seriesId, file, autoFocus, onAdded, onStatus }:  {
  id?: string; seriesId: number; file: SeriesFileDto; autoFocus?: boolean; onAdded: (id: number) => void;
  onStatus?: (status: { invalid: boolean; pending: boolean }) => void;
}) {
  const { t } = useLingui()
  const add = useAddChapter()
  const [number, setNumber] = useState<string | number>(() => parsedPart(file, 'Ch'))
  const [volume, setVolume] = useState<string | number>(() => parsedPart(file, 'Vol'))
  const [title, setTitle] = useState('')
  const chapterNumber = numberOrNull(number)
  const volumeNumber = numberOrNull(volume)
  const invalid = chapterNumber === null && volumeNumber === null && title.trim() === ''
  useEffect(() => { onStatus?.({ invalid, pending: add.isPending }) }, [onStatus, invalid, add.isPending])
  const submit = () => {
    const { fileName } = file
    const label = enteredChapterLabel(chapterNumber, volumeNumber, title)
    add.mutate(
      { seriesId, number: chapterNumber, volume: volumeNumber, title: title.trim() || null, relativePath: file.relativePath },
      {
        onSuccess: ({ id }) => { okToast(t`Added ${label} and linked it to ${fileName}`); onAdded(id) },
      },
    )
  }
  return (
    <Panel p="sm">
      <form
        id={id}
        onSubmit={(e) => {
          e.preventDefault()
          if (!invalid && !add.isPending) submit()
        }}
      >
        <Stack gap="xs">
          <Group grow align="flex-start" gap="xs">
            <NumberInput size="xs" label={t`Chapter`} value={number} onChange={setNumber} min={0} decimalScale={3} allowNegative={false} autoFocus={autoFocus} />
            <NumberInput size="xs" label={t`Volume`} value={volume} onChange={setVolume} min={0} allowDecimal={false} allowNegative={false} />
          </Group>
          <TextInput size="xs" label={t`Title`} value={title} onChange={(e) => setTitle(e.currentTarget.value)} />
          <Group justify="space-between" gap="xs" wrap="nowrap">
            <Text size="xs" c="var(--ink-3)">{invalid ? <Trans>A chapter with no number or volume needs a title.</Trans> : null}</Text>
            {!onStatus && (
              <Button size="xs" variant="light" type="submit" loading={add.isPending} disabled={invalid} leftSection={<IconPlus size={16} />}><Trans>Add and link</Trans></Button>
            )}
          </Group>
        </Stack>
      </form>
    </Panel>
  )
}

export function LinkFileToChaptersModal({ seriesId, file, onClose }:  { seriesId: number; file: SeriesFileDto | null; onClose: () => void }) {
  const { t, i18n } = useLingui()
  const opened = file !== null
  const chaptersQuery = useChapters(seriesId, opened)
  const { data: chapters, refetch } = chaptersQuery
  const phase = listState(chaptersQuery)
  const addFormId = useId()
  const [addStatus, setAddStatus] = useState({ invalid: true, pending: false })
  const link = useLinkChapters()
  const unlink = useUnlinkChapters()
  const [selected, setSelected] = useState<Set<number>>(new Set())
  const [initial, setInitial] = useState<Set<number>>(new Set())
  const [query, setQuery] = useState('')
  const [adding, setAdding] = useState(false)
  const anchor = useRef<number | null>(null)
  const seededFor = useRef<string | null>(null)
  useEffect(() => {
    if (!file) { seededFor.current = null; return }
    if (!chapters || seededFor.current === file.relativePath) return
    seededFor.current = file.relativePath
    const onFile = new Set(chapters.filter((c) => c.filePath === file.relativePath).map((c) => c.id))
    setInitial(onFile)
    setSelected(new Set(onFile))
    setQuery('')
    setAdding(false)
    anchor.current = null
  }, [file, chapters])
  const sorted = useMemo(() => { const rows = [...(chapters ?? [])]; rows.sort((a, b) => (a.number ?? Infinity) - (b.number ?? Infinity)); return rows }, [chapters])
  const addingFirst = (phase === 'empty' || phase === 'ready') && sorted.length === 0 && !!file
  const visible = useMemo(() => {
    const q = query.trim().toLocaleLowerCase()
    if (!q) return sorted
    return sorted.filter(
      (c) => chapterLabel(c).toLocaleLowerCase().includes(q) || (c.title ?? '').toLocaleLowerCase().includes(q) || (c.numberRaw ?? '').toLocaleLowerCase().includes(q),
    )
  }, [sorted, query, i18n.locale])
  const toggle = (id: number, shift: boolean) => {
    setSelected((prev) => {
      const next = new Set(prev)
      if (shift && anchor.current !== null) {
        const ids = visible.map((c) => c.id)
        const from = ids.indexOf(anchor.current)
        const to = ids.indexOf(id)
        if (from !== -1 && to !== -1) {
          const [lo, hi] = from < to ? [from, to] : [to, from]
          const turnOn = !prev.has(id)
          for (const rowId of ids.slice(lo, hi + 1)) {
            if (turnOn) next.add(rowId)
            else next.delete(rowId)
          }
          return next
        }
      }
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })
    anchor.current = id
  }
  const removed = useMemo(() => [...initial].filter((id) => !selected.has(id)), [initial, selected])
  const pending = link.isPending || unlink.isPending
  const confirm = async () => {
    if (!file) return
    const { fileName } = file
    const linkedPhrase = plural(selected.size, {
      one: '# chapter',
      other: '# chapters',
    })
    const unlinkedPhrase = plural(removed.length, {
      one: '# chapter',
      other: '# chapters',
    })
    try {
      if (removed.length > 0) { await unlink.mutateAsync(removed); setInitial(new Set(selected)) }
      if (selected.size > 0) await link.mutateAsync({ chapterIds: [...selected], relativePath: file.relativePath })
    } catch { return }
    okToast(selected.size === 0
          ? now`Unlinked ${unlinkedPhrase} from ${fileName}`
          : removed.length > 0 ? now`Linked ${linkedPhrase} to ${fileName} and unlinked ${unlinkedPhrase}` : now`Linked ${linkedPhrase} to ${fileName}`)
    onClose()
  }
  const missingCount = visible.filter((c) => !c.hasFile).length
  return (
    <FormModal opened={opened} onClose={onClose} size={MODAL_SIZE.default} title={t`Link chapters to this file`} description={ <Trans>Shift-click for a range. Unticking a chapter unlinks it.</Trans>} status={
          sorted.length === 0
            ? undefined
            : plural(selected.size, {
                one: '# chapter selected',
                other: '# chapters selected',
              })
        } actions={<><Button variant="default" onClick={onClose} disabled={pending || addStatus.pending}><Trans>Cancel</Trans></Button>
        {addingFirst && (
          <Button type="submit" form={addFormId} loading={addStatus.pending} disabled={addStatus.invalid} leftSection={<IconPlus size={16} />}><Trans>Add and link</Trans></Button>
        )}
        {sorted.length > 0 && (
          <Button disabled={selected.size === 0 && removed.length === 0} loading={pending} onClick={() => void confirm()}>
            {selected.size === 0 ? <Trans>Unlink</Trans> : <Trans>Link</Trans>}
          </Button>
        )}</>}>
      {file && (
          <Panel p="xs">
            <Group gap="xs" wrap="nowrap">
              <IconFileZip size={16} style={{ flexShrink: 0 }} />
              <MonoValue value={file.fileName} />
              {file.parsedLabel && (<Badge size="sm" variant="light" color={file.isVolume ? 'var(--volume)' : 'var(--neutral)'} className="tnum">{file.parsedLabel}</Badge>)}
            </Group>
          </Panel>
        )}
        {phase === 'pending' ? (
          <div className="modal-list" aria-busy="true" aria-label={t`Loading chapters…`}>
            {[52, 64, 40, 58].map((w) => (<div key={w} className="modal-list-row"><Skeleton h={16} w={16} /><Skeleton h={12} w={`${w}%`} /></div>))}
          </div>
        ) : phase === 'offline' ? (<EmptyState compact title={t`Not available offline`} />) : phase === 'error' ? (<ListError title={t`Couldn't load this series' chapters`} error={chaptersQuery.error} onRetry={refetch} />) : sorted.length === 0 ? (
          file && (<AddChapterForm key={file.relativePath} id={addFormId} seriesId={seriesId} file={file} onAdded={() => onClose()} onStatus={setAddStatus} />)
        ) : (
          <>
            <Group gap="xs" wrap="wrap">
              <SearchInput
                style={{ flex: '1 1 8rem', minWidth: 120 }} value={query} onChange={(e) => setQuery(e.currentTarget.value)}
                onClear={() => setQuery('')} placeholder={t`Filter chapters`} aria-label={t`Filter chapters`}
              />
              <Button
                size="xs" variant="default" disabled={missingCount === 0}
                onClick={() =>
                  setSelected((prev) => {
                    const next = new Set(prev)
                    for (const c of visible) if (!c.hasFile) next.add(c.id)
                    return next
                  })
                }
              >
                <Trans>Select missing ({missingCount})</Trans>
              </Button>
              <Button size="xs" variant="subtle" color="var(--neutral)" disabled={selected.size === 0} onClick={() => setSelected(new Set())}><Trans>Clear</Trans></Button>
              <Button size="xs" variant={adding ? 'light' : 'subtle'} leftSection={<IconPlus size={16} />} aria-expanded={adding} onClick={() => setAdding((open) => !open)}>
                <Trans>New chapter</Trans>
              </Button>
            </Group>
            {adding && file && (
              <AddChapterForm
                key={file.relativePath} seriesId={seriesId} file={file} autoFocus
                onAdded={(id) => { setInitial((prev) => new Set(prev).add(id)); setSelected((prev) => new Set(prev).add(id)); setAdding(false) }}
              />
            )}
            <ScrollArea.Autosize mah="min(400px, 45dvh)">
              <div className="modal-list">
                {visible.map((c) => {
                  const checked = selected.has(c.id)
                  const onOtherFile = c.hasFile && c.filePath !== file?.relativePath
                  const linkedHere = c.hasFile && !onOtherFile
                  return (
                    <UnstyledButton
                      key={c.id} className="modal-list-row" data-active={checked || undefined} onClick={(e) => toggle(c.id, e.shiftKey)}
                      disabled={pending} aria-pressed={checked} style={{ userSelect: 'none' }}
                    >
                      <Checkbox.Indicator checked={checked} size="xs" />
                      <Text size="sm" fw={500} c="var(--ink-hi)" className="tnum" style={{ whiteSpace: 'nowrap', minWidth: 56 }}>{chapterLabel(c)}</Text>
                      {!c.isOneShot && displayChapterTitle(c) ? (<Text size="sm" c="var(--ink-3)" truncate style={{ flex: 1, minWidth: 0 }}>{displayChapterTitle(c)}</Text>) : (<span style={{ flex: 1 }} />)}
                      {onOtherFile ? (<Badge size="sm" variant="outline" color="var(--neutral)" style={{ flexShrink: 0 }}><Trans>On another file</Trans></Badge>) : linkedHere ? (
                        <Badge size="sm" variant="light" color="var(--ok)" leftSection={<IconCheck size={11} />} style={{ flexShrink: 0 }}><Trans>Linked here</Trans></Badge>
                      ) : (<Badge size="sm" variant="light" color="var(--neutral)" style={{ flexShrink: 0 }}><Trans>Missing</Trans></Badge>)}
                    </UnstyledButton>
                  )
                })}
                {visible.length === 0 && (<EmptyState compact mood="asleep" title={t`No chapters match that filter.`} />)}
              </div>
            </ScrollArea.Autosize>
          </>
        )}
    </FormModal>
  )
}
