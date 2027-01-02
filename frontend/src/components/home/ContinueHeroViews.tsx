import { Suspense, type KeyboardEvent as ReactKeyboardEvent, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { useMediaQuery } from '@mantine/hooks'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { IconLayoutGrid, IconPhotoScan, IconX } from '../../lib/icons'
import { type LastPagesDto, useLastPages, useReadingMap } from '../../api/reader'
import type { HomeReadingItem } from '../../api/hooks'
import { reduceMotion } from '../../lib/a11yPrefs'
import { retryableLazy } from '../../lib/retryableLazy'
import { LazyBoundary, notifyLazyLoadFailed } from '../LazyOverlay'
import { ListError, listState } from '../ui/ListState'
import { serverChapterLabel } from '../../format'
import {
  CellActionLabel,
  CellPopover,
  CellSwatch,
  ChapterMapGrid,
  type CellKind,
  type MapCell,
  mapGeometry,
  useBoxWidth,
} from '../series/ChapterMap'
import { CELL_STATES, CELL_WORDS } from '../series/SeriesChapterMap'
import { EnlargeLastPagesChip, useLastPagesSurface } from '../series/lastPagesSurface'
import { LastPageTiles } from '../series/LastPagesStrip'
import { LastPagesWindow } from '../series/LastPagesWindow'
import { chapterShare, type HomeHeroPanel, isMatureRating, useHomeHeroPanel } from '../series/heroViews'
import { ReturnText } from './returnMove'

const LazyLastPagesEnlarged = retryableLazy(() =>
  import('../series/LastPagesEnlarged').then((m) => ({ default: m.LastPagesEnlarged })),
)

/** How long a panel takes to fade out before the card lets go of it. */
const CLOSE_MS = 180

/**
 * The Continue reading card's two views: the last pages read, or a map of the chapters you can read.
 * Both are opened by pills under the chapter line and shown between the copy and the five-week grid
 * (under the text when there is no room beside it). Which one is open is remembered per series.
 */
export function useHomeHeroViews(item: HomeReadingItem) {
  const mature = isMatureRating(item.contentRating)
  const [remembered, setRemembered] = useHomeHeroPanel(item.seriesId, mature)
  const [closing, setClosing] = useState(false)
  const [animate, setAnimate] = useState(false)
  const opener = useRef<HTMLButtonElement | null>(null)
  const pills = useRef(new Map<HomeHeroPanel, HTMLButtonElement>())
  // Fetched up front for the lead alone, so the pill knows whether there is anything to show.
  const pages = useLastPages(item.seriesId)
  // Nothing read that is still on disk: the pill goes, and a remembered "open" never shows an empty strip.
  const noPages = !pages.data
  const panel: HomeHeroPanel = remembered === 'pages' && noPages ? 'none' : remembered
  const closeTimer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(closeTimer.current), [])

  const open = (next: HomeHeroPanel, from: HTMLButtonElement) => {
    window.clearTimeout(closeTimer.current)
    setClosing(false)
    opener.current = from
    setAnimate(true)
    setRemembered(next)
  }
  const close = useCallback(
    (refocus = true) => {
      if (panel === 'none') return
      const back = opener.current ?? pills.current.get(panel) ?? null
      if (refocus) back?.focus()
      if (reduceMotion()) {
        setRemembered('none')
        return
      }
      setClosing(true)
      window.clearTimeout(closeTimer.current)
      closeTimer.current = window.setTimeout(() => {
        setClosing(false)
        setRemembered('none')
      }, CLOSE_MS)
    },
    [panel, setRemembered],
  )
  const toggle = (which: HomeHeroPanel, from: HTMLButtonElement) => {
    if (panel === which && !closing) close()
    else open(which, from)
  }

  // Still asking: the pill keeps its place, since the lead series almost always has pages to show.
  const pagesLoading = pages.isLoading
  return { item, mature, panel, closing, animate, pages: pages.data ?? null, noPages, pagesLoading, toggle, close, pills }
}

export type HomeHeroViews = ReturnType<typeof useHomeHeroViews>

/** "Last pages" and "N left", under the chapter line. Neutral, and pink only while their panel is open. */
export function HomeHeroPills({ views }: { views: HomeHeroViews }) {
  const { t } = useLingui()
  const { item, panel, closing } = views
  const left = item.unreadChapters
  const pagesOpen = panel === 'pages' && !closing
  const mapOpen = panel === 'map' && !closing
  const leftText = plural(left, { one: '# chapter left', other: '# chapters left' })
  if (views.noPages && !views.pagesLoading && left === 0) return null
  // Escape on the pill that opened a panel closes it too, not only from inside the panel.
  const onKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'Escape' || panel === 'none' || closing) return
    event.preventDefault()
    views.close()
  }
  return (
    <div className="home-pills" onKeyDown={onKeyDown}>
      {(!views.noPages || views.pagesLoading) && (
        <button
          ref={(el) => {
            if (el) views.pills.current.set('pages', el)
          }}
          type="button"
          className="home-pill"
          aria-expanded={pagesOpen}
          aria-controls={`home-pages-${item.seriesId}`}
          aria-label={pagesOpen ? t`Hide last pages` : t`Show last pages`}
          disabled={views.noPages}
          onClick={(event) => views.toggle('pages', event.currentTarget)}
        >
          <IconPhotoScan size={16} aria-hidden />
          <Trans>Last pages</Trans>
        </button>
      )}
      {left > 0 && (
        <button
          ref={(el) => {
            if (el) views.pills.current.set('map', el)
          }}
          type="button"
          className="home-pill"
          aria-expanded={mapOpen}
          aria-controls={`home-map-${item.seriesId}`}
          aria-label={mapOpen ? t`Hide reading map` : t`Show reading map, ${leftText}`}
          onClick={(event) => views.toggle('map', event.currentTarget)}
        >
          <IconLayoutGrid size={16} aria-hidden />
          <ReturnText seriesId={item.seriesId} text={plural(left, { one: '# left', other: '# left' })} />
        </button>
      )}
    </div>
  )
}

/** The space between the copy and the five-week grid where the chosen panel opens. */
export function HomeHeroStage({ views }: { views: HomeHeroViews }) {
  const { item, panel, closing } = views
  const rating = views.mature ? (item.contentRating ?? null) : null
  const surface = useLastPagesSurface(item.seriesId, rating)
  const [enlargedAttempt, setEnlargedAttempt] = useState(0)
  const onKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'Escape' || event.defaultPrevented) return
    event.preventDefault()
    views.close()
  }
  return (
    <div
      className="hstage"
      data-open={(panel !== 'none' && !closing) || undefined}
      data-closing={closing || undefined}
      data-anim={views.animate || undefined}
      onKeyDown={onKeyDown}
    >
      <div className="hstage-in">
        {panel === 'pages' && views.pages && (
          <div className="hpanel" id={`home-pages-${item.seriesId}`} inert={closing || undefined}>
            <div className="hhead">
              <span className="hhead-l">
                <IconPhotoScan size={16} aria-hidden />
                <Trans>Last pages</Trans>
                <span className="hhead-sub">
                  <PagesWhere data={views.pages} />
                </span>
              </span>
              <div className="hhead-actions">
                {surface.revealed && (
                  <EnlargeLastPagesChip
                    buttonRef={surface.enlargeBtnRef}
                    onPreload={LazyLastPagesEnlarged.preload}
                    onClick={surface.openEnlarged}
                  />
                )}
                <CloseChip onClose={() => views.close()} />
              </div>
            </div>
            {views.pages.strip ? (
              <LastPagesWindow
                data={views.pages}
                rating={rating}
                seriesId={item.seriesId}
                revealed={surface.revealed}
                onReveal={surface.reveal}
                enlarged={surface.enlarged}
                originRef={surface.originRef}
              />
            ) : (
              <LastPageTiles
                data={views.pages}
                rating={rating}
                scroll
                seriesId={item.seriesId}
                revealed={surface.revealed}
                onReveal={surface.reveal}
                enlarged={surface.enlarged}
                originRef={surface.originRef}
              />
            )}
            {surface.enlarged && !closing && (
              <LazyBoundary
                key={enlargedAttempt}
                onError={() => {
                  LazyLastPagesEnlarged.reset()
                  notifyLazyLoadFailed()
                  setEnlargedAttempt((n) => n + 1)
                  surface.closeEnlarged()
                }}
              >
                <Suspense fallback={null}>
                  <LazyLastPagesEnlarged
                    data={views.pages}
                    next={null}
                    originRef={surface.originRef}
                    onClose={surface.closeEnlarged}
                  />
                </Suspense>
              </LazyBoundary>
            )}
          </div>
        )}
        {panel === 'map' && <HomeReadingMap views={views} />}
      </div>
    </div>
  )
}

function CloseChip({ onClose }: { onClose: () => void }) {
  return (
    <button type="button" className="m-chip quiet" onClick={onClose}>
      <IconX size={13} aria-hidden />
      <Trans>Close</Trans>
    </button>
  )
}

function PagesWhere({ data }: { data: LastPagesDto }) {
  const chapter = serverChapterLabel(data.chapterLabel, false)
  const pageNumber = data.page + 1
  if (data.finished) return <Trans>{chapter} finished</Trans>
  if (data.strip) {
    const share = chapterShare(data)
    return <Trans>{chapter} · {share} in</Trans>
  }
  return <Trans>{chapter} · p. {pageNumber}</Trans>
}

/**
 * Home's map shows only chapters you can read (read, or on disk) and counts only those, so its legend
 * adds up to the pill's "N left". Never the whole of a long series: at most three rows (four on a
 * phone) around the current chapter, with counts at either end.
 */
function HomeReadingMap({ views }: { views: HomeHeroViews }) {
  const { t, i18n } = useLingui()
  const { item, closing } = views
  const navigate = useNavigate()
  const phone = useMediaQuery('(max-width: 40em)') ?? false
  const mapQuery = useReadingMap(item.seriesId, true)
  const data = mapQuery.data
  const started = item.page > 0
  const [boxRef, width] = useBoxWidth<HTMLDivElement>()
  const [popover, setPopover] = useState<{ cell: MapCell; el: HTMLButtonElement } | null>(null)

  const cells = useMemo<MapCell[]>(() => {
    if (!data) return []
    const word = (kind: CellKind) => i18n._(CELL_WORDS[kind])
    return data.chapters.map((c) => {
      const kind: CellKind = c.id === item.chapterId ? (started ? 'current' : 'next') : c.read ? 'read' : 'unread'
      const title = serverChapterLabel(c.label, false)
      const chapterNumber = c.number
      const number = chapterNumber !== null ? String(chapterNumber) : c.volume !== null ? `V${c.volume}` : '·'
      const page = kind === 'current' && item.pageCount > 0 ? item.page + 1 : null
      const pageCount = item.pageCount
      const gone = c.read && !c.onDisk
      const spokenState = kind === 'current' ? t`in progress` : word(kind)
      let state = gone ? t`Read, not on disk` : i18n._(CELL_STATES[kind])
      if (page !== null) state = t`In progress, page ${page} of ${pageCount}`
      let tip = gone ? t`${title} · ${spokenState} · not on disk` : `${title} · ${spokenState}`
      if (page !== null) tip = t`${tip} · page ${page} of ${pageCount}`
      let label = chapterNumber !== null ? t`Chapter ${chapterNumber}, ${spokenState}` : t`${title}, ${spokenState}`
      if (gone) label = t`${label}, not on disk`
      if (page !== null) label = t`${label}, page ${page} of ${pageCount}`
      return { key: String(c.id), chapterId: c.id, opens: c.onDisk ? c.id : null, number, kind, title, state, tip, label }
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [data, item.chapterId, item.page, item.pageCount, started, i18n.locale, t])

  const geometry = mapGeometry(Math.min(760, width || 600), cells.length, 'home', false, phone)
  const rows = phone ? 4 : 3
  const size = geometry.perRow * rows
  const here = cells.findIndex((c) => c.kind === 'current' || c.kind === 'next')
  let start = 0
  let shown = cells
  if (geometry.mode === 'dense' && cells.length > size) {
    const R = geometry.perRow
    const lastAligned = Math.floor((cells.length - 1) / R) * R - (rows - 1) * R
    start = Math.max(0, Math.min(Math.floor(Math.max(0, here) / R) * R - R, lastAligned))
    shown = cells.slice(start, start + size)
  }
  const before = start
  const after = cells.length - start - shown.length

  const readCount = cells.filter((c) => c.kind === 'read').length
  const unreadCount = cells.filter((c) => c.kind === 'unread').length
  const hereTitle = here >= 0 ? cells[here].title : null

  // A read chapter whose file is gone cannot open the reader; its series page can say why.
  const act = (cell: MapCell) => {
    navigate(cell.opens !== null ? `/read/${cell.opens}` : `/series/${item.seriesId}`)
  }
  const closePopover = useCallback((refocus: boolean) => {
    setPopover((current) => {
      if (refocus) current?.el.focus({ preventScroll: true })
      return null
    })
  }, [])

  return (
    <div className="hpanel hpanel-map" id={`home-map-${item.seriesId}`} inert={closing || undefined}>
      <div className="hhead">
        <span className="hhead-l">
          <IconLayoutGrid size={16} aria-hidden />
          <Trans>Reading map</Trans>
          {hereTitle && (
            <span className="hhead-sub">
              {started ? <Trans>{hereTitle} in progress</Trans> : <Trans>Next is {hereTitle}</Trans>}
            </span>
          )}
        </span>
        <CloseChip onClose={() => views.close()} />
      </div>
      <div className="cmap-host">
        {before > 0 && (
          <div className="hmap-end" data-end="before">
            <Plural value={before} one="# earlier" other="# earlier" />
          </div>
        )}
        <div ref={boxRef} className="cmap-box">
          {data ? (
            <ChapterMapGrid
              cells={shown}
              geometry={geometry}
              label={t`Chapters you can read`}
              onActivate={(cell, el) => (geometry.mode === 'dense' ? setPopover({ cell, el }) : act(cell))}
            />
          ) : listState(mapQuery) === 'pending' ? (
            <div className="cmap-loading" aria-hidden />
          ) : (
            <ListError
              title={t`Couldn't load the reading map`}
              error={mapQuery.error}
              onRetry={mapQuery.refetch}
              retrying={mapQuery.isFetching}
            />
          )}
        </div>
        {after > 0 && (
          <div className="hmap-end" data-end="after">
            <Plural value={after} one="# more" other="# more" />
          </div>
        )}
      </div>
      {data && (
        <div className="run-keys home-keys">
          <span className="run-key">
            <CellSwatch kind="read" />
            <span>
              <Plural value={readCount} one="# read" other="# read" />
            </span>
          </span>
          {here >= 0 && (
            <span className="run-key">
              <CellSwatch kind={started ? 'current' : 'next'} />
              <span>{started ? <Trans>1 in progress</Trans> : <Trans>1 up next</Trans>}</span>
            </span>
          )}
          {unreadCount > 0 && (
            <span className="run-key">
              <CellSwatch kind="unread" />
              <span>
                <Plural value={unreadCount} one="# unread" other="# unread" />
              </span>
            </span>
          )}
        </div>
      )}
      {popover && (
        <CellPopover
          anchor={popover.el}
          cell={popover.cell}
          primary={popover.cell.opens !== null}
          actionLabel={<CellActionLabel action={popover.cell.opens !== null ? 'open' : 'series'} />}
          action={() => act(popover.cell)}
          onClose={closePopover}
        />
      )}
    </div>
  )
}
