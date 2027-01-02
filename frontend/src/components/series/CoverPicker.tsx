import { type ReactNode, useEffect, useMemo, useState } from 'react'
import { Button, Group, NumberInput, SegmentedControl, Select, Skeleton, Stack, Text, TextInput } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { notifications } from '../../lib/toast'
import { IconBook, IconLink, IconPhoto } from '../../lib/icons'
import { useChapters, useSourceMappings, useSources } from '../../api/hooks'
import { pageUrl } from '../../api/reader'
import { type CoverPick, useCoverChapterPages, usePickSeriesCover } from '../../api/seriesMetadata'
import { useAuth } from '../../auth/AuthProvider'
import { chapterLabel } from './chapterTable'
import { EmptyState } from '../ui/EmptyState'
import { Thumb } from '../ui/Thumb'
import { ListError, listState, type ListPhase } from '../ui/ListState'

type Mode = 'page' | 'source' | 'url'

/**
 * The poster's other origins beside an upload: a page of a downloaded chapter, a linked source's
 * cover, or (admins only) an image URL. Each one locks the poster like an upload does.
 */
export function CoverPicker({ seriesId }: { seriesId: number }) {
  const { t } = useLingui()
  const { me } = useAuth()
  const [mode, setMode] = useState<Mode>('page')
  const pick = usePickSeriesCover()

  const apply = (next: CoverPick) =>
    pick.mutate(
      { seriesId, pick: next },
      { onSuccess: () => notifications.show({ message: t`Poster replaced`, color: 'var(--ok)' }) },
    )

  const modes = [
    { value: 'page', label: <ModeLabel icon={<IconBook size={16} />} text={t`Chapter page`} /> },
    { value: 'source', label: <ModeLabel icon={<IconPhoto size={16} />} text={t`Source cover`} /> },
    ...(me?.isAdmin ? [{ value: 'url', label: <ModeLabel icon={<IconLink size={16} />} text={t`Image URL`} /> }] : []),
  ]

  return (
    <Stack gap="xs" mt={4}>
      <SegmentedControl size="xs" value={mode} onChange={(next) => setMode(next as Mode)} data={modes} />
      {mode === 'page' && <PagePick seriesId={seriesId} busy={pick.isPending} onPick={apply} />}
      {mode === 'source' && <SourcePick seriesId={seriesId} busy={pick.isPending} onPick={apply} />}
      {mode === 'url' && me?.isAdmin && <UrlPick busy={pick.isPending} onPick={apply} />}
    </Stack>
  )
}

function ModeLabel({ icon, text }: { icon: ReactNode; text: string }) {
  return (
    <Group gap={6} wrap="nowrap" justify="center">
      {icon}
      <span>{text}</span>
    </Group>
  )
}

/** A picker row's place while its list loads, or why it could not load. */
function PickerState({ phase, errorTitle, error, onRetry }: {
  phase: Exclude<ListPhase, 'empty' | 'ready'>
  errorTitle: string
  error: unknown
  onRetry: () => unknown
}) {
  const { t } = useLingui()
  if (phase === 'offline') return <EmptyState compact title={t`Not available offline`} />
  if (phase === 'error') return <ListError title={errorTitle} error={error} onRetry={onRetry} />
  return (
    <Group align="flex-end" gap="sm" wrap="nowrap" className="delayed-fallback" aria-busy>
      <Stack gap={4} style={{ flex: 1 }}>
        <Skeleton h={12} w={64} radius="sm" />
        <Skeleton h={30} radius="sm" />
      </Stack>
      <Skeleton h={30} w={110} radius="sm" />
    </Group>
  )
}

interface PickProps {
  busy: boolean
  onPick: (pick: CoverPick) => void
}

function PagePick({ seriesId, busy, onPick }: PickProps & { seriesId: number }) {
  const { t } = useLingui()
  const chaptersQuery = useChapters(seriesId)
  const chapters = chaptersQuery.data
  const downloaded = useMemo(() => (chapters ?? []).filter((c) => c.hasFile), [chapters])
  const [chapterId, setChapterId] = useState<number | null>(null)
  const [page, setPage] = useState(1)
  const { data: pages } = useCoverChapterPages(seriesId, chapterId)
  const pageCount = pages?.pageCount ?? 0
  const [thumb, setThumb] = useState<string | null>(null)

  useEffect(() => {
    let live = true
    if (chapterId == null || pageCount === 0) {
      setThumb(null)
      return
    }
    void pageUrl(chapterId, Math.min(page, pageCount) - 1, true).then((url) => live && setThumb(url))
    return () => {
      live = false
    }
  }, [chapterId, page, pageCount])

  const phase = listState(chaptersQuery, downloaded.length)
  if (phase === 'empty') {
    return <EmptyState compact mood="asleep" title={t`No chapter of this series is downloaded yet.`} />
  }
  if (phase !== 'ready') {
    return (
      <PickerState
        phase={phase}
        errorTitle={t`Couldn't load the chapters`}
        error={chaptersQuery.error}
        onRetry={chaptersQuery.refetch}
      />
    )
  }

  return (
    <Group align="flex-end" gap="sm" className="cover-pick-row">
      {/* Always mounted, so the chapter field keeps its width when a page arrives. */}
      <Thumb size="lg" width={56} src={thumb} className="cover-pick-thumb" />
      <Select
        className="cover-pick-main"
        size="xs"
        label={t`Chapter`}
        placeholder={t`Pick a chapter`}
        searchable
        data={downloaded.map((c) => ({ value: String(c.id), label: chapterLabel(c) }))}
        value={chapterId == null ? null : String(chapterId)}
        onChange={(next) => {
          setChapterId(next == null ? null : Number(next))
          setPage(1)
        }}
      />
      <NumberInput
        w={96}
        size="xs"
        label={t`Page`}
        value={page}
        onChange={(next) => setPage(typeof next === 'number' ? next : 1)}
        min={1}
        max={Math.max(pageCount, 1)}
        allowDecimal={false}
        allowNegative={false}
        disabled={pageCount === 0}
      />
      <Button
        size="xs"
        variant="default"
        loading={busy}
        disabled={chapterId == null || pageCount === 0}
        onClick={() => chapterId != null && onPick({ from: 'page', chapterId, page: Math.min(page, pageCount) - 1 })}
      >
        <Trans>Use this page</Trans>
      </Button>
    </Group>
  )
}

function SourcePick({ seriesId, busy, onPick }: PickProps & { seriesId: number }) {
  const { t } = useLingui()
  const mappingsQuery = useSourceMappings(seriesId)
  const sourcesQuery = useSources()
  const mappings = mappingsQuery.data
  const sources = sourcesQuery.data
  const usable = useMemo(() => {
    const byName = new Map((sources ?? []).map((s) => [s.name, s]))
    return (mappings ?? []).flatMap((m) => {
      const source = byName.get(m.sourceName)
      return m.enabled && source?.enabled && source.provider !== 'suwayomi'
        ? [{ value: String(m.id), label: source.displayName }]
        : []
    })
  }, [mappings, sources])
  const [mappingId, setMappingId] = useState<string | null>(null)
  const chosen = mappingId ?? usable[0]?.value ?? null

  const failed = mappingsQuery.isError ? mappingsQuery : sourcesQuery
  const phase = listState(
    { data: mappings && sources, isError: mappingsQuery.isError || sourcesQuery.isError, error: failed.error },
    usable.length,
  )
  if (phase === 'empty') {
    return <EmptyState compact mood="asleep" title={t`No linked source can supply a cover.`} />
  }
  if (phase !== 'ready') {
    return (
      <PickerState
        phase={phase}
        errorTitle={t`Couldn't load the linked sources`}
        error={failed.error}
        onRetry={() => Promise.all([mappingsQuery.refetch(), sourcesQuery.refetch()])}
      />
    )
  }

  return (
    <Group align="flex-end" gap="sm" className="cover-pick-row">
      <Select className="cover-pick-main" size="xs" label={t`Source`} data={usable} value={chosen} onChange={setMappingId} allowDeselect={false} />
      <Button
        size="xs"
        variant="default"
        loading={busy}
        disabled={chosen == null}
        onClick={() => chosen != null && onPick({ from: 'source', mappingId: Number(chosen) })}
      >
        <Trans>Use its cover</Trans>
      </Button>
    </Group>
  )
}

function UrlPick({ busy, onPick }: PickProps) {
  const { t } = useLingui()
  const [url, setUrl] = useState('')
  const valid = /^https?:\/\/\S+$/i.test(url.trim())

  return (
    <Stack gap={4}>
      <Group align="flex-end" gap="sm" className="cover-pick-row">
        <TextInput
          className="cover-pick-main"
          size="xs"
          label={t`Image URL`}
          placeholder="https://"
          value={url}
          onChange={(e) => setUrl(e.currentTarget.value)}
        />
        <Button size="xs" variant="default" loading={busy} disabled={!valid} onClick={() => onPick({ from: 'url', url: url.trim() })}>
          <Trans>Fetch</Trans>
        </Button>
      </Group>
      <Text size="xs" c="var(--ink-4)">
        <Trans>Maki downloads the image itself, from a public address only.</Trans>
      </Text>
    </Stack>
  )
}
