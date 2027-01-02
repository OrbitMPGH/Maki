import '../../styles/reader'
import { Suspense, type ComponentProps } from 'react'
import { Switch } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { ReaderManifest } from '../../api/reader'
import { LazyBoundary } from '../../components/LazyOverlay'
import { serverChapterLabel } from '../../format'
import { retryableLazy } from '../../lib/retryableLazy'
import NotesMargin from './NotesMargin'
import { OVERLAY_Z } from './overlayZ'

const LazyNotesPanel = retryableLazy(() => import('../../components/notes/NotesPanel'))
const LazyNotesDropdown = retryableLazy(() =>
  import('../../components/notes/NotesDropdown').then((m) => ({ default: m.NotesDropdown })),
)

/** The chapter's notes: beside the page on a wide screen, and in a dropdown or a phone's drawer. */
export default function ReaderNotes({
  manifest,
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
  /** Null while no notes stand beside the page. */
  margin: Omit<ComponentProps<typeof NotesMargin>, 'chapterId' | 'seriesId' | 'pageCount'> | null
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
  const { chapterId, seriesId, pageCount } = manifest
  const label = serverChapterLabel(manifest.label)
  const body = { chapterId, seriesId, page, pinPage: page, pageCount, initialThreadId: threadId, onGoToPage }
  return (
    <>
      {margin && (
        <NotesMargin
          key={`notes-margin-${chapterId}`}
          chapterId={chapterId}
          seriesId={seriesId}
          pageCount={pageCount}
          {...margin}
        />
      )}
      {loaded && (
        <LazyBoundary onError={onLoadFailed}>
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
                title={t`Notes, ${serverChapterLabel(manifest.label)}`}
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
        </LazyBoundary>
      )}
    </>
  )
}
