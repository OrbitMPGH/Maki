import '../../styles/notes.css'
import { Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type CSSProperties, type MouseEvent } from 'react'
import { createPortal, flushSync } from 'react-dom'
import { Button, Popover } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import { notePage, type NoteDto } from '../../api/notes'
import NoteBody from '../../components/notes/NoteBody'
import NoteComposer, { type ComposerValues } from '../../components/notes/NoteComposer'
import { retryableLazy } from '../../lib/retryableLazy'
import { notesEscapeCloses } from '../../components/notes/notesEscape'
import NoteThread from '../../components/notes/NoteThread'
import { useAuthorLabel } from '../../components/notes/useAuthorLabel'
import { NoteDialogLayerContext } from '../../components/notes/noteDialogLayer'
import { useNotesWorkspace, type NotesWorkspace } from '../../components/notes/useNotesWorkspace'
import { IconChevronRight, IconLock, IconMessages, IconPlus, IconUsers } from '../../lib/icons'
import { OVERLAY_Z } from './overlayZ'
import { STRIP_SHIFT } from './useAutoScroll'
import { Note } from '../../components/ui/Note'
import { useShownInline } from '../../lib/inlineErrors'

const LazyNotesPanelBody = retryableLazy(() =>
  import('../../components/notes/NotesPanel').then((m) => ({ default: m.NotesPanelBody })),
)

/** A note's delete confirmation opens above the reader's overlays. */
const READER_NOTE_LAYER = { zIndex: OVERLAY_Z + 1 }

/** Space between the page edge and the notes, and between the notes and the screen edge. */
const GAP = 24
const MAX_WIDTH = 360
/** Narrower than this and a card cannot hold a readable line, so the page gets a tab instead. */
const MIN_WIDTH = 240

type PagedGeometry = { kind: 'paged'; gutter: number; x: number; top: number; bottom: number }
type StripGeometry = {
  kind: 'strip'
  gutter: number
  host: HTMLElement
  /** The pages' right edge, measured inside the strip. */
  edge: number
  /** The same edge on screen. */
  x: number
  /** Where each page starts, from the top of the strip. */
  tops: Map<number, number>
  /** These pages have left the strip: the last place they had. */
  gone?: true
}
type Geometry = PagedGeometry | StripGeometry

function shownBox(element: Element): DOMRect | null {
  const style = getComputedStyle(element)
  if (style.display === 'none' || style.visibility === 'hidden' || style.position === 'fixed') return null
  const box = element.getBoundingClientRect()
  return box.width > 0 && box.height > 0 ? box : null
}

/** How far a running movement has an element off its place, sideways. */
const movedBy = (element: Element) => parseFloat(getComputedStyle(element).translate) || 0

function measurePaged(surface: HTMLElement): PagedGeometry | null {
  const host = surface.querySelector('.reader-paged')
  if (!host) return null
  let right = -Infinity
  let top = Infinity
  let bottom = -Infinity
  for (const child of host.querySelectorAll(':scope > .reader-leaf:not([data-beside]) > *')) {
    const box = shownBox(child)
    if (!box) continue
    right = Math.max(right, box.right)
    top = Math.min(top, box.top)
    bottom = Math.max(bottom, box.bottom)
  }
  if (right === -Infinity) return null
  // A page being dragged, or still moving into place, is measured where it comes to rest.
  right -= movedBy(host) + movedBy(surface)
  const frame = surface.getBoundingClientRect()
  return {
    kind: 'paged',
    gutter: frame.right - movedBy(surface) - right,
    x: right,
    top: Math.max(top, frame.top),
    bottom: Math.min(bottom, frame.bottom),
  }
}

function measureStrip(surface: HTMLElement, chapterId: number, pages: number[]): StripGeometry | null {
  const host = surface.querySelector<HTMLElement>('.reader-continuous')
  if (!host) return null
  const tops = new Map<number, number>()
  let edge = 0
  // The strip can hold another chapter, whose pages have the same numbers.
  const part = host.querySelector(`.reader-strip-part[data-chapter="${chapterId}"]`)
  for (const page of pages) {
    const image = part?.querySelector<HTMLElement>(`[data-chapter-page="${page}"]`)
    if (!image || image.offsetWidth === 0) continue
    // A strip page cut short is laid out in its own box (ContinuousView's StripPage), which is then its offset parent.
    const box = image.offsetParent !== host && image.offsetParent instanceof HTMLElement ? image.offsetParent : null
    edge = Math.max(edge, (box?.offsetLeft ?? 0) + image.offsetLeft + image.offsetWidth)
    tops.set(page, (box?.offsetTop ?? 0) + image.offsetTop)
  }
  if (tops.size === 0) return null
  const x = host.getBoundingClientRect().left - movedBy(surface) + edge
  return { kind: 'strip', gutter: host.clientWidth - edge, host, edge, x, tops }
}

/** Where the pages are on screen, re-measured as they load, resize and turn. */
function useGeometry(surface: HTMLElement | null, vertical: boolean, chapterId: number, stripPages: number[], layoutKey: string, kept: boolean) {
  const [geometry, setGeometry] = useState<Geometry | null>(null)
  const pagesKey = stripPages.join(',')

  const measure = useCallback(() => {
    const now = !surface
      ? null
      : vertical
        ? measureStrip(surface, chapterId, pagesKey ? pagesKey.split(',').map(Number) : [])
        : measurePaged(surface)
    // A note still being written outlives the pages it stands beside.
    setGeometry((was) => now ?? (!kept || was === null ? null : was.kind === 'strip' ? { ...was, gone: true } : was))
  }, [surface, vertical, chapterId, pagesKey, kept])

  useLayoutEffect(() => {
    measure()
  }, [measure, layoutKey])

  useEffect(() => {
    if (!surface) return
    let frame = 0
    const schedule = () => {
      cancelAnimationFrame(frame)
      frame = requestAnimationFrame(measure)
    }
    const resize = new ResizeObserver(schedule)
    resize.observe(surface)
    const host = surface.querySelector(vertical ? '.reader-continuous' : '.reader-paged')
    if (host) resize.observe(host)
    // Images report their size by loading, which neither a resize of the frame nor a re-render sees.
    surface.addEventListener('load', schedule, true)
    // The chapter above has gone, in this frame, and the notes have to stay by their pages in it.
    const onShift = () => flushSync(measure)
    surface.addEventListener(STRIP_SHIFT, onShift)
    return () => {
      cancelAnimationFrame(frame)
      resize.disconnect()
      surface.removeEventListener('load', schedule, true)
      surface.removeEventListener(STRIP_SHIFT, onShift)
    }
  }, [surface, vertical, measure, layoutKey])

  return geometry
}

/** Clicks on the notes must not reach the page underneath as a tap. */
const keepToNotes = (event: MouseEvent) => event.stopPropagation()

function CompactNote({ note, folded, anchored, onOpen }: { note: NoteDto; folded: boolean; anchored: boolean; onOpen: () => void }) {
  const { t } = useLingui()
  const authorLabel = useAuthorLabel()
  const replies = note.replies?.length ?? 0
  const shared = note.visibility === 'shared'
  return (
    <article
      className="notes-margin-card"
      data-anchored={anchored || undefined}
      onClick={(event) => {
        if ((event.target as HTMLElement).closest('a, .note-spoiler, button')) return
        onOpen()
      }}
    >
      <button type="button" className="notes-margin-card-head" aria-expanded={false} onClick={onOpen}>
        <span className="notes-margin-author">{note.deleted ? <Trans>Note deleted</Trans> : authorLabel(note)}</span>
        {shared ? <IconUsers size={12} aria-label={t`Shared`} /> : <IconLock size={12} aria-label={t`Private`} />}
        {folded && (
          <span className="notes-margin-show">
            <Trans>Show</Trans>
          </span>
        )}
      </button>
      {!note.deleted && !folded && (
        <div className="notes-margin-text">
          <NoteBody text={note.body} />
        </div>
      )}
      {replies > 0 && (
        <span className="notes-margin-replies">
          <Plural value={replies} one="# reply" other="# replies" />
        </span>
      )}
    </article>
  )
}

function MarginNote({
  note,
  workspace,
  folded,
  anchored,
  pageCount,
  onGoToPage,
}: {
  note: NoteDto
  workspace: NotesWorkspace
  folded: boolean
  anchored: boolean
  pageCount: number
  onGoToPage?: (page: number) => void
}) {
  const [open, setOpen] = useState(false)
  if (!open) return <CompactNote note={note} folded={folded} anchored={anchored} onOpen={() => setOpen(true)} />
  return (
    <div className="notes-margin-open" data-anchored={anchored || undefined}>
      <NoteDialogLayerContext.Provider value={READER_NOTE_LAYER}>
        <NoteThread
          note={note}
          actions={workspace.threadActions}
          readOnly={workspace.readOnly}
          pageCount={pageCount}
          onGoToPage={onGoToPage}
          {...workspace.who}
        />
      </NoteDialogLayerContext.Provider>
      <Button variant="subtle" color="var(--neutral)" size="compact-xs" className="notes-margin-less" onClick={() => setOpen(false)}>
        <Trans>Show less</Trans>
      </Button>
    </div>
  )
}

function PageNotes({
  page,
  notes,
  workspace,
  fold,
  pageCount,
  onGoToPage,
  addable = true,
}: {
  page: number
  notes: NoteDto[]
  workspace: NotesWorkspace
  fold: (note: NoteDto) => boolean
  pageCount: number
  onGoToPage?: (page: number) => void
  /** Offers its own "+ Note"; the strip has one shared button instead. */
  addable?: boolean
}) {
  const [composing, setComposing] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const pageNumber = page + 1

  const create = async (values: ComposerValues) => {
    setError(null)
    try {
      await workspace.create(values)
    } catch (e) {
      setError(errorText(e))
      throw e
    }
    setComposing(false)
  }

  return (
    <section className="notes-margin-group">
      <div className="notes-margin-head">
        <span>
          <Trans>Page {pageNumber}</Trans>
        </span>
        {addable && !composing && !workspace.readOnly && (
          <button type="button" className="notes-margin-add" onClick={() => setComposing(true)}>
            <IconPlus size={16} aria-hidden />
            <Trans>Note</Trans>
          </button>
        )}
      </div>
      {notes.map((note) => (
        <MarginNote
          key={note.id}
          note={note}
          workspace={workspace}
          folded={fold(note)}
          anchored
          pageCount={pageCount}
          onGoToPage={onGoToPage}
        />
      ))}
      {composing && (
        <div className="notes-margin-compose">
          <NoteComposer
            pinPage={page}
            {...workspace.who}
            pending={workspace.mutations.create.isPending}
            disabled={workspace.readOnly}
            error={error}
            onSubmit={create}
            onCancel={() => setComposing(false)}
          />
        </div>
      )}
    </section>
  )
}

function ChapterNotes({
  notes,
  workspace,
  fold,
  pageCount,
  onGoToPage,
}: {
  notes: NoteDto[]
  workspace: NotesWorkspace
  fold: (note: NoteDto) => boolean
  pageCount: number
  onGoToPage?: (page: number) => void
}) {
  const [open, setOpen] = useState(false)
  if (notes.length === 0) return null
  const count = notes.length
  return (
    <section className="notes-margin-group">
      <button type="button" className="notes-margin-section" aria-expanded={open} onClick={() => setOpen((o) => !o)}>
        <span>
          <Plural value={count} one="# note on the whole chapter" other="# notes on the whole chapter" />
        </span>
        <IconChevronRight size={16} aria-hidden style={{ transform: open ? 'rotate(90deg)' : undefined }} />
      </button>
      {open &&
        notes.map((note) => (
          <MarginNote
            key={note.id}
            note={note}
            workspace={workspace}
            folded={fold(note)}
            anchored={false}
            pageCount={pageCount}
            onGoToPage={onGoToPage}
          />
        ))}
    </section>
  )
}

type ChromeLift = 'none' | 'bar' | 'strip'

/**
 * The scrolling strip's one way to write a note: it stays put at the foot of the margin and names
 * the page in view, rather than a button that jumps from page to page as they scroll past.
 */
function StripAdd({
  page,
  workspace,
  style,
  lift,
  kept,
  chapter,
}: {
  page: number
  workspace: NotesWorkspace
  style: CSSProperties
  lift: ChromeLift
  /** The reader has gone on to another chapter: only a note already being written still has a place here. */
  kept: boolean
  /** That chapter's name, once it isn't the one on the screen. */
  chapter?: string
}) {
  // Held while writing, so scrolling on does not move the note to another page.
  const [pinned, setPinned] = useState<number | null>(null)
  const [error, setError] = useState<string | null>(null)
  const pageNumber = page + 1

  if (workspace.readOnly || (kept && pinned === null)) return null

  const create = async (values: ComposerValues) => {
    setError(null)
    try {
      await workspace.create(values)
    } catch (e) {
      setError(errorText(e))
      throw e
    }
    setPinned(null)
  }

  return (
    <div className="notes-strip-add notes-surface" data-lift={lift} style={style} onClick={keepToNotes}>
      {pinned === null ? (
        <button type="button" className="notes-margin-add" onClick={() => setPinned(page)}>
          <IconPlus size={16} aria-hidden />
          <Trans>Note on page {pageNumber}</Trans>
        </button>
      ) : (
        <div className="notes-margin-compose">
          {kept && <div className="notes-margin-head">{chapter}</div>}
          <NoteComposer
            key={pinned}
            pinPage={pinned}
            {...workspace.who}
            pending={workspace.mutations.create.isPending}
            disabled={workspace.readOnly}
            error={error}
            onSubmit={create}
            onCancel={() => setPinned(null)}
          />
        </div>
      )}
    </div>
  )
}

/** A page with notes but no room beside it: a tab on the screen edge that opens them. */
function PageTab({
  page,
  count,
  chapterId,
  seriesId,
  pageCount,
  onGoToPage,
}: {
  page: number
  count: number
  chapterId: number
  seriesId: number
  pageCount: number
  onGoToPage?: (page: number) => void
}) {
  const { t } = useLingui()
  const [opened, setOpened] = useState(false)
  // A delete confirmation opened from the list sits outside the dropdown, so the popover holds still under it.
  const [dialogOpen, setDialogOpen] = useState(false)
  const layer = useMemo(() => ({ ...READER_NOTE_LAYER, onDialogChange: setDialogOpen }), [])
  const dropdown = useRef<HTMLDivElement>(null)
  const pageNumber = page + 1

  // Captured ahead of the reader's own Escape, which would otherwise leave the chapter.
  useEffect(() => {
    if (!opened || dialogOpen) return
    const onEscape = (event: KeyboardEvent) => {
      if (event.key !== 'Escape' || event.isComposing) return
      event.preventDefault()
      if (notesEscapeCloses(event, dropdown.current)) setOpened(false)
    }
    window.addEventListener('keydown', onEscape, true)
    return () => window.removeEventListener('keydown', onEscape, true)
  }, [opened, dialogOpen])

  return (
    <Popover
      opened={opened}
      onChange={setOpened}
      width="min(400px, calc(100vw - 24px))"
      position="left-start"
      offset={8}
      shadow="lg"
      zIndex={OVERLAY_Z}
      closeOnEscape={false}
      closeOnClickOutside={!dialogOpen}
      returnFocus
    >
      <Popover.Target>
        <button
          type="button"
          className="notes-page-tab"
          aria-label={t`Notes on page ${pageNumber} (${count})`}
          aria-expanded={opened}
          onClick={() => setOpened((o) => !o)}
        >
          <IconMessages size={16} aria-hidden />
          <span>{count}</span>
        </button>
      </Popover.Target>
      <Popover.Dropdown ref={dropdown} className="notes-dropdown notes-surface" p={0}>
        <div className="notes-dropdown-head">
          <span className="notes-dropdown-title">
            <Trans>Page {pageNumber}</Trans>
          </span>
        </div>
        {opened && (
          <Suspense fallback={null}>
            <NoteDialogLayerContext.Provider value={layer}>
              <LazyNotesPanelBody
                chapterId={chapterId}
                seriesId={seriesId}
                page={page}
                pinPage={page}
                pageCount={pageCount}
                lockPage
                onGoToPage={(target) => {
                  setOpened(false)
                  onGoToPage?.(target)
                }}
              />
            </NoteDialogLayerContext.Provider>
          </Suspense>
        )}
      </Popover.Dropdown>
    </Popover>
  )
}

/**
 * A chapter's notes beside the pages, where a reader reads them: the notes on the page in view sit
 * in the margin next to it, in a scrolling strip each page's notes travel with that page. Without
 * room for a margin, the pages that have notes get a tab on the screen edge instead.
 */
export default function NotesMargin({
  surface,
  vertical,
  shownPages,
  page,
  chapterId,
  seriesId,
  pageCount,
  finished,
  zoomed,
  layoutKey,
  lift = 'none',
  kept = false,
  writing = false,
  chapter,
  onGoToPage,
}: {
  surface: HTMLElement | null
  vertical: boolean
  /** The pages on screen in paged layouts, one or a spread. */
  shownPages: number[]
  /** The page in view. */
  page: number
  chapterId: number
  seriesId: number
  pageCount: number
  /** Read to the end, so other people's notes no longer need folding. */
  finished: boolean
  /** Zoomed past the fit, where the page fills the screen and the margin would sit on top of it. */
  zoomed: boolean
  /** Changes whenever the pages may have moved: a turn, a layout or fit change. */
  layoutKey: string
  /** What of the reader's chrome is up at the foot of the screen, which the strip's add chip clears. */
  lift?: ChromeLift
  /** The reader has gone on to another chapter, and these notes stay for one still being written. */
  kept?: boolean
  /** A note is being written, so the margin stays while the pages are away or on their way. */
  writing?: boolean
  /** The chapter's name, shown while `kept`. */
  chapter?: string
  onGoToPage?: (page: number) => void
}) {
  const workspace = useNotesWorkspace(chapterId, seriesId)
  const { roots } = workspace
  const notesFailed = workspace.notes.data === undefined && workspace.notes.isError && !workspace.unavailable
  useShownInline(workspace.notes.error, notesFailed)

  const byPage = useMemo(() => {
    const map = new Map<number, NoteDto[]>()
    for (const note of roots) {
      const at = notePage(note, pageCount)
      if (at === null) continue
      map.set(at, [...(map.get(at) ?? []), note])
    }
    return map
  }, [roots, pageCount])
  const wholeChapter = useMemo(() => roots.filter((note) => notePage(note, pageCount) === null), [roots, pageCount])

  const stripPages = useMemo(() => {
    if (!vertical) return []
    const pages = new Set(byPage.keys())
    pages.add(page)
    if (wholeChapter.length > 0) pages.add(0)
    return [...pages].sort((a, b) => a - b)
  }, [vertical, byPage, page, wholeChapter.length])

  const geometry = useGeometry(surface, vertical, chapterId, stripPages, layoutKey, kept || writing)
  const width = geometry ? Math.min(MAX_WIDTH, geometry.gutter - 2 * GAP) : 0
  const roomy = geometry !== null && !zoomed && width >= MIN_WIDTH

  // A note being written keeps its tab when scrolling on changes the page.
  const tabPages = useRef<number[]>([])
  if (!writing) tabPages.current = vertical ? [page] : shownPages

  const fold = useCallback(
    (note: NoteDto) => !finished && !note.isMine && note.deleted === null && note.visibility === 'shared',
    [finished],
  )

  // Each page's notes start level with the page; when the notes above run past that point, they
  // are pushed down below them instead of overlapping. Set on the DOM directly, so it reruns when
  // a thread opens or closes without another render.
  const column = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const host = column.current
    if (!host) return
    const groups = [...host.children] as HTMLElement[]
    const place = () => {
      let floor = -Infinity
      for (const group of groups) {
        const top = Math.max(Number(group.dataset.top), floor)
        group.style.top = `${top}px`
        floor = top + group.offsetHeight + 16
      }
    }
    place()
    const resize = new ResizeObserver(place)
    for (const group of groups) resize.observe(group)
    return () => resize.disconnect()
  })

  // The strip's add chip needs no notes, so it is up as soon as the pages have a place, not after the list.
  const stripWhilePending = !notesFailed && roomy && geometry.kind !== 'paged'
  if (workspace.notes.data === undefined && !stripWhilePending) {
    // Pending stays empty: the margin has no fixed shape to hold. A failure says so where the tabs sit.
    if (!notesFailed) return null
    return (
      <div className="notes-page-tabs notes-surface">
        <div className="notes-load-failed">
          <Note
            tone="danger"
            role="alert"
            action={
              <Button
                size="compact-xs"
                variant="default"
                loading={workspace.notes.isFetching}
                onClick={() => void workspace.notes.refetch()}
              >
                <Trans>Retry</Trans>
              </Button>
            }
          >
            <Trans>Couldn't load the notes on this chapter.</Trans>
          </Note>
        </div>
      </div>
    )
  }

  if (!roomy) {
    const tabbed = tabPages.current.filter((p) => (byPage.get(p)?.length ?? 0) > 0)
    if (tabbed.length === 0) return null
    return (
      <div className="notes-page-tabs notes-surface">
        {tabbed.map((p) => (
          <PageTab
            key={`${chapterId}-${p}`}
            page={p}
            count={byPage.get(p)?.length ?? 0}
            chapterId={chapterId}
            seriesId={seriesId}
            pageCount={pageCount}
            onGoToPage={onGoToPage}
          />
        ))}
      </div>
    )
  }

  const shared = { workspace, fold, pageCount, onGoToPage }

  if (geometry.kind === 'paged') {
    return (
      <aside
        className="notes-margin notes-surface"
        data-lift={lift}
        onClick={keepToNotes}
        style={
          {
            left: geometry.x,
            width: width + GAP,
            top: geometry.top + 12,
            maxHeight: Math.max(160, geometry.bottom - geometry.top - 24),
            '--notes-top': `${geometry.top + 12}px`,
          } as CSSProperties
        }
      >
        {kept && <div className="notes-margin-head">{chapter}</div>}
        {[...shownPages]
          .sort((a, b) => a - b)
          .map((p) => (
            <PageNotes key={`${chapterId}-${p}`} page={p} notes={byPage.get(p) ?? []} {...shared} />
          ))}
        <ChapterNotes key={chapterId} notes={wholeChapter} {...shared} />
      </aside>
    )
  }

  const groups = [...geometry.tops].filter(([p]) => byPage.has(p) || (p === 0 && wholeChapter.length > 0))
  return (
    <>
      {createPortal(
        <div ref={column} className="notes-strip-column" style={{ left: geometry.edge, width: width + GAP, visibility: geometry.gone && 'hidden' }}>
          {groups.map(([p, top]) => (
            <div
              key={`${chapterId}-${p}`}
              className="notes-strip-group notes-surface"
              data-top={top}
              style={{ top }}
              onClick={keepToNotes}
            >
              {p === 0 && <ChapterNotes notes={wholeChapter} {...shared} />}
              {byPage.has(p) && <PageNotes page={p} notes={byPage.get(p) ?? []} addable={false} {...shared} />}
            </div>
          ))}
        </div>,
        geometry.host,
      )}
      <StripAdd page={page} workspace={workspace} lift={lift} kept={kept} chapter={chapter} style={{ left: geometry.x + GAP, width }} />
    </>
  )
}
