import '../../styles/reader'
import { Suspense, useCallback, useEffect, useRef, useState, type ComponentProps } from 'react'
import { Switch } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { ReaderManifest } from '../../api/reader'
import { LazyBoundary } from '../../components/LazyOverlay'
import { NoteDraftContext } from '../../components/notes/noteDrafts'
import { serverChapterLabel } from '../../format'
import { retryableLazy } from '../../lib/retryableLazy'
import NotesMargin from './NotesMargin'
import { OVERLAY_Z } from './overlayZ'

const LazyNotesPanel = retryableLazy(() => import('../../components/notes/NotesPanel'))
const LazyNotesDropdown = retryableLazy(() =>
  import('../../components/notes/NotesDropdown').then((m) => ({ default: m.NotesDropdown })),
)

/**
 * What a notes surface was last drawn for. It stays on the chapter a note was started in until the text
 * is saved or thrown away: in Continuous, scrolling on is enough to change the chapter. `away` while the
 * pages are not there to stand beside, `byPage` where turning the page would take the note along too.
 */
function useKeptChapter<T extends { manifest: ReaderManifest }>(now: T, away: boolean, byPage = false) {
  const [drafts, setDrafts] = useState(0)
  const draft = useCallback((by: 1 | -1) => setDrafts((count) => count + by), [])
  const last = useRef(now)
  const same = last.current.manifest.chapterId === now.manifest.chapterId
  if (drafts === 0 || (same && !away && !byPage)) last.current = now
  return { shown: last.current, kept: away || last.current.manifest.chapterId !== now.manifest.chapterId, draft, writing: drafts > 0 }
}

/** The chapter's notes: beside the page on a wide screen, and in a dropdown or a phone's drawer. */
export default function ReaderNotes({
  manifest,
  away,
  onDraft,
  margin,
  loaded,
  onLoadFailed,
  opened,
  onClose,
  phoneSheet,
  page,
  threadId,
  onGoToPage,
  beside,
  onBeside,
}: {
  manifest: ReaderManifest
  /** Another chapter is still opening. */
  away: boolean
  /** Told whether a note holds text that isn't saved yet. */
  onDraft: (writing: boolean) => void
  /** Null while no notes stand beside the page. On the end screen and between chapters only a note being written does. */
  margin: Omit<ComponentProps<typeof NotesMargin>, 'chapterId' | 'seriesId' | 'pageCount' | 'kept' | 'writing' | 'chapter'> | null
  /** The panel has been opened once this visit; its code loads then. */
  loaded: boolean
  onLoadFailed: () => void
  opened: boolean
  onClose: () => void
  phoneSheet: boolean
  /** The page a new note is pinned to, null on the end screen. */
  page: number | null
  /** The thread an inbox link points at. */
  threadId: number | null
  onGoToPage: (page: number) => void
  beside: boolean
  onBeside: (beside: boolean) => void
}) {
  const { t } = useLingui()
  const besidePage = useKeptChapter({ manifest, page: margin?.page ?? 0, shownPages: margin?.shownPages ?? [], finished: margin?.finished ?? false }, away || page === null, margin?.vertical === false)
  const list = useKeptChapter({ manifest, page }, away)
  const writing = besidePage.writing || list.writing
  useEffect(() => {
    onDraft(writing)
    return () => onDraft(false)
  }, [onDraft, writing])
  const { chapterId, seriesId, pageCount } = list.shown.manifest
  const label = serverChapterLabel(list.shown.manifest.label)
  const body = {
    chapterId,
    seriesId,
    page: list.shown.page,
    pinPage: list.shown.page,
    pageCount,
    initialThreadId: threadId,
    onGoToPage: list.kept ? undefined : onGoToPage,
  }
  return (
    <>
      {margin && ((!away && page !== null) || besidePage.writing) && (
        <NoteDraftContext.Provider value={besidePage.draft}>
          <NotesMargin
            key={`notes-margin-${besidePage.shown.manifest.chapterId}`}
            chapterId={besidePage.shown.manifest.chapterId}
            seriesId={besidePage.shown.manifest.seriesId}
            pageCount={besidePage.shown.manifest.pageCount}
            {...margin}
            page={besidePage.shown.page}
            shownPages={besidePage.shown.shownPages}
            finished={besidePage.shown.finished}
            kept={besidePage.kept}
            writing={besidePage.writing}
            chapter={serverChapterLabel(besidePage.shown.manifest.label)}
            onGoToPage={besidePage.kept ? undefined : margin.onGoToPage}
          />
        </NoteDraftContext.Provider>
      )}
      {loaded && (
        <LazyBoundary onError={onLoadFailed}>
          <NoteDraftContext.Provider value={list.draft}>
            <Suspense fallback={null}>
              {phoneSheet ? (
                <LazyNotesPanel
                  key={`notes-${chapterId}`}
                  opened={opened}
                  onClose={onClose}
                  chapterLabel={label}
                  inReader
                  zIndex={OVERLAY_Z}
                  {...body}
                />
              ) : (
                <LazyNotesDropdown
                  key={`notes-${chapterId}`}
                  opened={opened}
                  onClose={onClose}
                  title={t`Notes, ${serverChapterLabel(list.shown.manifest.label)}`}
                  zIndex={OVERLAY_Z}
                  headerExtra={
                    <Switch
                      size="xs"
                      label={t`Beside the page`}
                      checked={beside}
                      onChange={(event) => onBeside(event.currentTarget.checked)}
                    />
                  }
                  {...body}
                />
              )}
            </Suspense>
          </NoteDraftContext.Provider>
        </LazyBoundary>
      )}
    </>
  )
}
