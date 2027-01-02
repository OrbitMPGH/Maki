import '../../styles/reader'
import { type CSSProperties, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { actionFor, buildKeyMap, comboFromEvent, pressesControl, useShortcutBindings } from '../../lib/shortcuts'
import { useModalHistory } from '../../lib/useModalHistory'
import { ActionIcon, Button, Center, Group, Portal, SegmentedControl, Stack, Text } from '@mantine/core'
import { IconArrowLeft, IconX } from '../../lib/icons'
import { isTextField } from '../ui/closeGuard'
import { MetaList } from '../ui/MetaList'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { holdSeriesPreview, previewPageUrl, useSeriesPreview } from '../../api/preview'
import type { ShortlistSource } from '../../api/shortlist'
import { useCoverColour } from '../../lib/coverTint'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { useReaderSettings } from '../../api/reader'
import { useReadingProfiles } from '../../api/readingProfiles'
import ContinuousView from '../../pages/reader/ContinuousView'
import PagedView from '../../pages/reader/PagedView'
import { DEFAULT_PREFS } from '../../pages/reader/prefs'
import { pagesFrom, usePreload } from '../../pages/reader/usePageUrls'
import { useReaderGround } from '../../pages/reader/useEdgeBackground'
import { useShownInline } from '../../lib/inlineErrors'
import { useCoversWindow } from '../../lib/pageEdges'
import { PreviewEnd } from './PreviewEnd'
import type { AddToLibrary } from './useAddToLibrary'

const NATIVE_SCROLL_KEYS = new Set(['Space', 'Shift+Space', 'PageDown', 'PageUp'])

type PreviewMode = 'paged' | 'vertical'

/**
 * Reads the first chapter of a series that is not in the library, stacked over the Discover card.
 * `PreviewChapterButton` owns the server job; this only reads it.
 * Nothing here reports progress, reading time or bookmarks, and prefs changes stay in this session:
 * a preview is a look, not a read.
 */
export function SeriesPreviewReader({
  providerId,
  title,
  coverUrl,
  seriesType,
  onClose,
  onBackToSeries = onClose,
  add,
  shortlistSource,
  onLeave,
}: {
  providerId: string
  title: string
  coverUrl: string | null
  seriesType: string | null
  onClose: () => void
  /** The "Back to the series" buttons. Callers opened from a list, not the series modal, open the series here. */
  onBackToSeries?: () => void
  /** The add flow of whoever opened this, so the last page adds with the folder and settings chosen there. */
  add: AddToLibrary
  /** What a save from the last page counts as. Null for a title opened from the shortlist. */
  shortlistSource: ShortlistSource | null
  /** Closes this and the window it stands over, back to where the title was found. */
  onLeave: () => void
}) {
  const { t } = useLingui()
  useEffect(() => holdSeriesPreview(providerId), [providerId])
  useCoversWindow()
  // Back closes the preview and leaves the title's window under it.
  useModalHistory(true, onClose)
  const { data: preview, error: lostError } = useSeriesPreview(providerId, true)
  useShownInline(lostError)

  // What the user reads this type of series with elsewhere: their defaults, then the profile that
  // claims the type, the same order the real reader resolves in for a series without an override.
  const { data: settings } = useReaderSettings()
  const { data: profiles } = useReadingProfiles()
  const prefs = useMemo(() => {
    const claimed = seriesType ? profiles?.find((p) => p.seriesTypes.includes(seriesType)) : undefined
    return { ...DEFAULT_PREFS, ...settings?.defaults, ...claimed?.prefs }
  }, [settings, profiles, seriesType])
  const [modeChoice, setModeChoice] = useState<PreviewMode | null>(null)
  const mode: PreviewMode = modeChoice ?? (prefs.mode === 'vertical' ? 'vertical' : 'paged')

  const pageCount = preview?.pageCount ?? 0
  const version = preview?.version ?? null
  // Pages land roughly in order but not exactly, and a reader can only show a gap-free run.
  const readyCount = useMemo(() => {
    const ready = preview?.ready ?? []
    const gap = ready.indexOf(false)
    return gap === -1 ? ready.length : gap
  }, [preview?.ready])
  // The fetching notes count every page that has arrived, gaps included.
  const arrivedCount = useMemo(() => (preview?.ready ?? []).filter(Boolean).length, [preview?.ready])
  const complete = pageCount > 0 && readyCount === pageCount

  const [urls, setUrls] = useState<string[]>([])
  useEffect(() => {
    if (!version || readyCount === 0) {
      setUrls([])
      return
    }
    let cancelled = false
    void Promise.all(
      Array.from({ length: readyCount }, (_, i) => previewPageUrl(providerId, i, version)),
    ).then((resolved) => {
      if (!cancelled) setUrls(resolved)
    })
    return () => {
      cancelled = true
    }
  }, [providerId, version, readyCount])

  const [page, setPage] = useState(0)
  const [seekVersion, setSeekVersion] = useState(0)
  const [atEnd, setAtEnd] = useState(false)
  const endTint = useCoverColour(atEnd ? coverUrl : null)
  const endCover = useRef<HTMLImageElement>(null)
  const seekToPage = useCallback((index: number) => {
    setPage(index)
    setSeekVersion((v) => v + 1)
  }, [])

  // A new version is a different source's pages, so the old position means nothing.
  useEffect(() => {
    setPage(0)
    setAtEnd(false)
  }, [version])

  const preloadPages = useMemo(
    () => pagesFrom(page, mode === 'vertical' ? 0 : prefs.preload),
    [page, mode, prefs.preload],
  )
  usePreload(urls, preloadPages)
  // The same ground as the reader, so Auto resolves to a colour and a light ground darkens the ink.
  const ground = useReaderGround(prefs.background, urls, page, page, mode === 'vertical')

  const next = useCallback(() => {
    if (atEnd) return
    if (page + 1 < pageCount) seekToPage(page + 1)
    else if (complete) setAtEnd(true)
  }, [atEnd, page, pageCount, complete, seekToPage])

  const previous = useCallback(() => {
    if (atEnd) setAtEnd(false)
    else if (page > 0) seekToPage(page - 1)
  }, [atEnd, page, seekToPage])

  const pastEnd = useCallback(() => {
    if (complete) setAtEnd(true)
  }, [complete])

  const rtl = prefs.direction === 'rtl'
  const root = useRef<HTMLDivElement>(null)
  const surfaceRef = useRef<HTMLDivElement>(null)
  const shortcutBindings = useShortcutBindings()
  const keyMap = useMemo(() => buildKeyMap(shortcutBindings, rtl), [shortcutBindings, rtl])
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => {
      if (event.defaultPrevented) return
      const target = event.target instanceof Element ? event.target : null
      // A search opened over the preview keeps its keys.
      if (isTextField(target)) return
      const combo = comboFromEvent(event)
      // Space on a button reached by keyboard presses it. The button that opened the preview is behind it.
      if (combo && root.current?.contains(target) && target?.matches(':focus-visible') && pressesControl(target, combo)) return
      if (combo === 'Escape') {
        event.preventDefault()
        event.stopPropagation()
        onClose()
        return
      }
      const action = combo ? actionFor(keyMap, combo) : undefined
      switch (action) {
        case 'reader.next':
          event.preventDefault()
          next()
          break
        case 'reader.previous':
          event.preventDefault()
          previous()
          break
        case 'reader.screenDown':
        case 'reader.screenUp': {
          const up = action === 'reader.screenUp'
          if (mode !== 'vertical' || atEnd) {
            event.preventDefault()
            if (up) previous()
            else next()
          } else if (combo && !NATIVE_SCROLL_KEYS.has(combo)) {
            // The browser scrolls the strip itself for Space and Page Up/Down; any other key bound here is scrolled by hand.
            event.preventDefault()
            const strip = surfaceRef.current
            if (strip) strip.scrollBy({ top: (up ? -0.9 : 0.9) * strip.clientHeight, behavior: scrollBehavior() })
          }
          break
        }
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [keyMap, mode, atEnd, next, previous, onClose])

  const onSurfaceClick = (event: React.MouseEvent<HTMLDivElement>) => {
    if (!prefs.tapZones || mode === 'vertical') return
    const bounds = event.currentTarget.getBoundingClientRect()
    const ratio = (event.clientX - bounds.left) / bounds.width
    if (ratio < 0.33) {
      if (rtl) next()
      else previous()
    } else if (ratio > 0.67) {
      if (rtl) previous()
      else next()
    }
  }

  const failure = lostError?.message ?? (preview?.status === 'failed' ? preview.error : null)
  const source = preview?.sourceDisplayName
  const chapterLabel = preview?.chapterLabel
  const pageNumber = page + 1
  const readyPages = arrivedCount

  const chapterName = chapterLabel ? t`Chapter ${chapterLabel}` : t`First chapter`
  const label = `${title}: ${chapterName}`

  const waitingForPage = urls.length === 0 || (mode === 'paged' && page >= urls.length)
  // Once pages show, the rest keep arriving; the badge says so until the chapter is all here.
  const fetchingNote =
    !complete && !waitingForPage
      ? plural(pageCount, {
          one: `Fetching, ${readyPages} of # page`,
          other: `Fetching, ${readyPages} of # pages`,
        })
      : null
  let body: React.ReactNode
  if (failure) {
    body = (
      <Center h="100%">
        <Stack align="center" gap="sm" maw={420} px="md">
          <Text c="var(--reader-ink-2)" ta="center" className="reader-ground-text">
            {failure}
          </Text>
          <Button variant="light" onClick={onBackToSeries} leftSection={<IconArrowLeft size={16} />}>
            <Trans>Back to the series</Trans>
          </Button>
        </Stack>
      </Center>
    )
  } else if (atEnd) {
    body = (
      <div
        className="reader-end"
        data-tint={endTint ? '' : undefined}
        style={endTint ? ({ '--reader-end-tint': endTint } as CSSProperties) : undefined}
      >
        <div className="reader-end-body">
          <div className="reader-end-finished">
            {coverUrl && <img ref={endCover} className="reader-end-cover" src={coverUrl} alt="" />}
            <div className="reader-end-heading">
              <span className="reader-end-eyebrow">
                <Trans>End of the preview</Trans>
              </span>
              <h1 className="reader-end-title">{chapterName}</h1>
              <span className="reader-end-series">{title}</span>
            </div>
          </div>
          <PreviewEnd
            providerId={providerId}
            title={title}
            coverUrl={coverUrl}
            coverRef={endCover}
            add={add}
            shortlistSource={shortlistSource}
            onLeave={onLeave}
            onBackToSeries={onBackToSeries}
            onStay={() => setAtEnd(false)}
          />
        </div>
      </div>
    )
  } else if (waitingForPage) {
    body = (
      <Center h="100%">
        <Stack align="center" gap="md">
          <div className="reader-page-skeleton" aria-hidden />
          <Text fz="sm" c="var(--reader-ink-3)" className="tnum reader-ground-text">
            {!source ? (
              <Trans>Looking for a source…</Trans>
            ) : pageCount > 0 ? (
              <>
                {plural(pageCount, {
                  one: `Fetching from ${source}, ${readyPages} of # page`,
                  other: `Fetching from ${source}, ${readyPages} of # pages`,
                })}
              </>
            ) : (
              <Trans>Fetching from {source}…</Trans>
            )}
          </Text>
        </Stack>
      </Center>
    )
  } else {
    body = (
      <div
        ref={surfaceRef}
        className="reader-surface"
        data-scroll={mode === 'vertical' ? 'vertical' : undefined}
        onClick={onSurfaceClick}
      >
        {mode === 'vertical' ? (
          <>
            <ContinuousView
              urls={urls}
              page={page}
              onPageChange={setPage}
              seekVersion={seekVersion}
              onPastEnd={pastEnd}
              hasNext={complete}
              pastEndLabel={<Trans>Scroll to finish the preview</Trans>}
              fit={prefs.fit}
              scale={prefs.scale}
              maxWidth={prefs.maxWidth}
              gap={prefs.pageGap}
              label={label}
            />
            {!complete && (
              <Center py="xl">
                <div className="reader-page-skeleton" aria-hidden />
              </Center>
            )}
          </>
        ) : (
          <PagedView
            urls={urls}
            spread={[page]}
            fit={prefs.fit}
            direction={prefs.direction}
            zoom={1}
            scale={prefs.scale}
            label={label}
            onMeasure={ground.note}
          />
        )}
      </div>
    )
  }

  return (
    <Portal>
      <div
        ref={root}
        className="reader-root"
        data-preview
        data-ground={ground.light ? 'light' : undefined}
        style={{ background: ground.background }}
      >
        <div className="reader-bar reader-bar-top" data-visible onClick={(e) => e.stopPropagation()}>
          <Group gap="sm" wrap="nowrap" px="md" h="100%">
            <ActionIcon variant="subtle" color="var(--neutral)" aria-label={t`Close preview`} onClick={onClose}>
              <IconX size={18} />
            </ActionIcon>
            <div style={{ minWidth: 0, flex: 1 }}>
              <Text fz="sm" fw={600} truncate>
                {title}
              </Text>
              <Text fz="xs" c="var(--ink-3)" truncate>
                {source ? (
                  <Trans>
                    Preview of {chapterName} from {source}
                  </Trans>
                ) : (
                  <Trans>Preview</Trans>
                )}
              </Text>
            </div>
            <SegmentedControl
              aria-label={t`Reading mode`}
              size="xs"
              value={mode}
              onChange={(value) => setModeChoice(value as PreviewMode)}
              data={[
                { value: 'paged', label: t`Paged` },
                { value: 'vertical', label: t`Scroll` },
              ]}
            />
          </Group>
        </div>

        <div className="reader-preview-body">{body}</div>

        {(prefs.showPageNumber || fetchingNote) && pageCount > 0 && !atEnd && !failure && (
          <div className="reader-page-badge">
            <MetaList inline items={[prefs.showPageNumber && `${pageNumber} / ${pageCount}`, fetchingNote]} />
          </div>
        )}
      </div>
    </Portal>
  )
}
