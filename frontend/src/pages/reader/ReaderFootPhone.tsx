import '../../styles/reader'
import { useLayoutEffect, useRef, type ReactNode } from 'react'
import { UnstyledButton, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { formatReadingTime } from '../../format'
import {
  IconAdjustmentsHorizontal,
  IconBookmark,
  IconBookmarkFilled,
  IconChevronLeft,
  IconChevronRight,
  IconLayoutGrid,
  IconListDetails,
  IconNote,
} from '../../lib/icons'
import { notifications } from '../../lib/toast'
import type { BarBookmark, BarEnhance, BarNotes, BarPlace, ReaderFootProps } from './barParts'
import { loadChapterList } from './ChapterListWindow'
import { timeLeft } from './endScreen'
import { FootScrubber } from './ReaderFootTools'
import { isPendingPhase } from './ServerEnhanceStatus'

/** The smallest a tool's name gets, in px. Under it the name takes a second line. */
const SMALLEST_NAME = 10

/** The chapter at one end of the page bar, by its number, on the side where it lies. Empty where there is none. */
function ChapterEnd({ side, rtl, place }: { side: 'left' | 'right'; rtl: boolean; place: BarPlace }) {
  const forward = (side === 'right') !== rtl
  if (!(forward ? place.hasNext : place.hasPrevious)) return <span className="reader-foot-end" />
  const number = forward ? place.nextNumber : place.previousNumber
  return (
    <UnstyledButton className="reader-foot-end" data-side={side} onClick={forward ? place.onNextChapter : place.onPrevChapter}>
      <VisuallyHidden>{forward ? <Trans>Next chapter</Trans> : <Trans>Previous chapter</Trans>}</VisuallyHidden>
      {side === 'left' && <IconChevronLeft size={16} aria-hidden />}
      {number != null && <span className="tnum">{number}</span>}
      {side === 'right' && <IconChevronRight size={16} aria-hidden />}
    </UnstyledButton>
  )
}

/**
 * Makes the names under the tools as small as the longest one needs, all of them alike, so
 * "Lesezeichen" fits a fifth of a narrow phone.
 */
function useNamesFit(locale: string) {
  const row = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const el = row.current
    if (!el) return
    const fit = () => {
      const names = [...el.querySelectorAll<HTMLElement>('.reader-tool-name')]
      el.style.removeProperty('--tool-name-fit')
      el.removeAttribute('data-wrap')
      const size = names.length > 0 ? parseFloat(getComputedStyle(names[0]).fontSize) : 0
      const share = Math.min(1, ...names.map((name) => name.clientWidth / Math.max(1, name.scrollWidth)))
      if (size === 0 || share === 1) return
      const smallest = Math.min(1, SMALLEST_NAME / size)
      el.style.setProperty('--tool-name-fit', String(Math.max(smallest, share)))
      if (share < smallest) el.setAttribute('data-wrap', '')
    }
    fit()
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(fit)
    observer.observe(el)
    // Larger text changes the names and not the row around them.
    for (const name of el.querySelectorAll('.reader-tool-name')) observer.observe(name)
    // Until the text font is in, the names are measured in another one.
    void document.fonts?.ready.then(fit)
    return () => observer.disconnect()
  }, [locale])
  return row
}

function Tool({ icon, name, on, ...button }: { icon: ReactNode; name: ReactNode; on?: boolean } & Record<string, unknown>) {
  return (
    <UnstyledButton className="reader-tool" data-on={on || undefined} {...button}>
      <span className="reader-tool-icon" aria-hidden>
        {icon}
      </span>
      <span className="reader-tool-name">{name}</span>
    </UnstyledButton>
  )
}

/** The bottom bar on a phone: the page bar between the chapters around it, and five tools by name. */
export default function ReaderFootPhone({
  manifest,
  prefs,
  place,
  tools,
  bookmark,
  notes,
  enhance,
  settings,
  settingsOpen,
  onSettings,
  onSettingsNear,
  status,
}: ReaderFootProps & {
  bookmark: BarBookmark
  notes: BarNotes
  enhance: BarEnhance
  settingsOpen: boolean
  onSettings: () => void
  /** A finger is on View: its sheet can load. */
  onSettingsNear: () => void
  /** Stands under the page bar, after the time left. */
  status?: ReactNode
}) {
  const { t, i18n } = useLingui()
  const row = useNamesFit(i18n.locale)
  const rtl = prefs.direction === 'rtl'
  const left = timeLeft(manifest, place.page)
  const chapterLeft = left ? formatReadingTime(left.chapter) : null
  const noteCount = notes.count
  return (
    <div className="reader-foot">
      <div className="reader-foot-pages">
        <ChapterEnd side="left" rtl={rtl} place={place} />
        <div className="reader-foot-middle">
          <FootScrubber manifest={manifest} rtl={rtl} place={place} />
          <div className="reader-foot-caption tnum">
            <span className="reader-foot-page">
              {place.pageLabel} / {place.window?.count ?? manifest.pageCount}
            </span>
            {chapterLeft !== null && <span>{t`${chapterLeft} left`}</span>}
            {status}
          </div>
        </div>
        <ChapterEnd side="right" rtl={rtl} place={place} />
      </div>
      <div ref={row} className="reader-foot-tools">
        <Tool
          icon={<IconListDetails size={20} />}
          name={<Trans>Chapters</Trans>}
          aria-haspopup="dialog"
          aria-expanded={tools.chaptersOpen}
          onPointerDown={loadChapterList}
          onClick={() => tools.onChapters(true)}
        />
        <Tool
          icon={<IconLayoutGrid size={20} />}
          name={<Trans>Pages</Trans>}
          on={tools.stripOpen}
          aria-pressed={tools.stripOpen}
          onClick={tools.onToggleStrip}
        />
        <Tool
          icon={bookmark.on ? <IconBookmarkFilled size={20} /> : <IconBookmark size={20} />}
          name={<Trans>Bookmark</Trans>}
          on={bookmark.on}
          aria-pressed={bookmark.on}
          aria-disabled={bookmark.disabled || undefined}
          // A finger gets no tooltip, so the press says why.
          onClick={() => {
            if (bookmark.offline) notifications.show({ message: t`Bookmarks need a connection` })
            else if (!bookmark.disabled) bookmark.onToggle()
          }}
        />
        <Tool
          icon={
            <>
              <IconNote size={20} />
              {noteCount > 0 && <span className="reader-tool-count tnum">{noteCount}</span>}
            </>
          }
          name={<Trans>Notes</Trans>}
          aria-label={noteCount > 0 ? t`Notes (${noteCount})` : undefined}
          aria-haspopup="dialog"
          aria-expanded={notes.open}
          onClick={notes.onToggle}
        />
        <Tool
          icon={
            <span className="reader-compare" data-phase={enhance.phase ?? undefined}>
              <span className="reader-compare-button" data-busy={isPendingPhase(enhance.phase) || undefined}>
                <IconAdjustmentsHorizontal size={20} />
              </span>
            </span>
          }
          name={<Trans context="reader settings, a noun">View</Trans>}
          aria-haspopup="dialog"
          aria-expanded={settingsOpen}
          onPointerDown={onSettingsNear}
          onClick={onSettings}
        />
      </div>
      {settings}
    </div>
  )
}
