import { useLayoutEffect, useRef, type RefObject } from 'react'
import { useMediaQuery } from '@mantine/hooks'
import { Link, useLocation } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { useHomeReading, type HomeReadingItem } from '../../api/hooks'
import { serverChapterLabel } from '../../format'
import { useConnectivity } from '../../lib/connectivity'
import { IconBook } from '../../lib/icons'
import { useBottomEdge, useBottomEdgeOwner } from '../../lib/pageEdges'
import { workerControlsPage } from '../../lib/pwa/serviceWorker'
import { useOfflineChapters } from '../../pwa/offlineChapters'
import { ProgressBar } from '../ui/ProgressBar'
import { Thumb } from '../ui/Thumb'
import { useFoldOnScroll } from './useFoldOnScroll'
import '../../styles/phone-bar.css'

/** Home shows the same chapter larger, and nobody reads from Settings. "/" is on its way to a page. */
const NOT_ON = ['/home', '/settings']
const offered = (pathname: string) => pathname !== '/' && !NOT_ON.some((p) => pathname === p || pathname.startsWith(`${p}/`))

/** The chapter to go on with, or null on that series' own page and when it can't be opened. */
function useLastChapter(pathname: string): HomeReadingItem | null {
  // list-state: no chapter to show, or no answer, is no strip
  const { data } = useHomeReading(undefined, true, true)
  const offline = useConnectivity() === 'offline'
  const { records } = useOfflineChapters()

  const item = data?.continueReading[0]
  if (!item) return null
  // That series' own page has its own button.
  if (pathname === `/series/${item.seriesId}` || pathname.startsWith(`/series/${item.seriesId}/`)) return null
  if (offline) {
    const state = records.get(item.chapterId)?.state
    if ((state !== 'saved' && state !== 'stale') || !workerControlsPage()) return null
  }
  return item
}

function BottomEdge({ dock }: { dock: RefObject<HTMLElement | null> }) {
  useBottomEdge('last-chapter', dock, { page: false })
  return null
}

/**
 * The chapter read last, standing on the phone bar on every page but its own. It folds away while the
 * page scrolls down. The page keeps room for it all the same (`data-last-chapter`), so folding moves nothing.
 */
export function LastChapterStrip() {
  const { pathname } = useLocation()
  // A phone on its side, or a window shared with another app: the rows need the room.
  const tall = useMediaQuery('(min-height: 30rem)', true, { getInitialValueInEffect: false })
  // Its own component, so that on Home only Home reads the list.
  return offered(pathname) && tall && <LastChapter pathname={pathname} />
}

function LastChapter({ pathname }: { pathname: string }) {
  const item = useLastChapter(pathname)
  const here = item !== null
  useLayoutEffect(() => {
    if (!here) return
    const main = document.getElementById('main')
    main?.setAttribute('data-last-chapter', '')
    return () => main?.removeAttribute('data-last-chapter')
  }, [here])
  return item && <Strip item={item} />
}

function Strip({ item }: { item: HomeReadingItem }) {
  const { t } = useLingui()
  const dock = useRef<HTMLDivElement>(null)
  const selecting = useBottomEdgeOwner('selection-bar')
  const folded = useFoldOnScroll(dock, true)
  const away = selecting || folded

  const { seriesTitle, pageCount } = item
  const chapter = serverChapterLabel(item.chapterLabel)
  // Spoken in full: "Ch. 106" is read out letter by letter.
  const number = /(?:^|\s)Ch\.\s*(\S+)$/.exec(item.chapterLabel)?.[1]
  // Rows from Kavita carry no page count, and page 0 is a chapter not started.
  const paged = item.page > 0 && pageCount > 0
  const pageNumber = item.page + 1
  const name = number
    ? paged
      ? t`Continue ${seriesTitle}, chapter ${number}, page ${pageNumber} of ${pageCount}`
      : t`Continue ${seriesTitle}, chapter ${number}`
    : paged
      ? t`Continue ${seriesTitle}, ${chapter}, page ${pageNumber} of ${pageCount}`
      : t`Continue ${seriesTitle}, ${chapter}`

  return (
    <>
      <div ref={dock} className="last-chapter-dock" data-away={away || undefined} inert={away}>
        <Link to={`/read/${item.chapterId}`} className="last-chapter" aria-label={name}>
          <Thumb src={item.coverUrl} width={32} />
          <span className="last-chapter-text">
            <span className="last-chapter-title">{seriesTitle}</span>
            <span className="last-chapter-place tnum">
              {paged ? t`${chapter} · page ${pageNumber} of ${pageCount}` : chapter}
            </span>
          </span>
          <span className="last-chapter-open">
            <IconBook size={20} />
          </span>
          {paged && <ProgressBar kind="read" value={pageNumber} max={pageCount} size={3} />}
        </Link>
      </div>
      {/* After the dock, whose ref it reads as it mounts. */}
      {!away && <BottomEdge dock={dock} />}
    </>
  )
}
