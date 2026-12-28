import '../../styles/needs-you.css'
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { UnstyledButton } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { useNeedsYou, type NeedsYouArea, type NeedsYouEntry, type NeedsYouKind } from '../../api/needsYou'
import { IconAlertTriangle, IconChevronDown } from '../../lib/icons'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { onPageScroll, pageScrollTop } from '../../lib/pageScroll'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useLastExit } from '../../lib/reflow'
import { Panel } from '../ui/Panel'
import { Reflow } from '../ui/Reflow'
import { SectionHeader } from '../ui/SectionHeader'
import { describeNeedsYou } from './describe'
import { NeedsYouRow } from './NeedsYouRow'
import { needsRowId, useNeedsYouActions } from './useNeedsYouActions'
import { useNeedsYouWords } from './useNeedsYouWords'

/** What a page shows in a form of its own: Activity's pause banner, and Scrobble's list of series to match. */
const OWN_FORM: Partial<Record<NeedsYouArea | 'all', NeedsYouKind>> = {
  activity: 'downloads-paused',
  scrobble: 'tracker-no-match',
}

const MOST = 5
/** Notifications isn't about what is stuck, so it only says the worst of it. On a phone three filled the first screen. */
const MOST_OF_ALL = 3
const MOST_OF_ALL_ON_A_PHONE = 1

/** Within this of the top nothing is being read further down yet. */
const TOP_PX = 8

const NONE: NeedsYouEntry[] = []

/**
 * Whether the group may stand. It opens above what someone may already be reading or about to press, so one
 * that comes after the page only opens while the page is at its top, and waits for that otherwise.
 * `firstAtOnce` lets the first answer open it anywhere.
 */
function useOpening(any: boolean, answered: boolean, firstAtOnce: boolean): { open: boolean; moves: boolean } {
  const [open, setOpen] = useState(any)
  const [moves, setMoves] = useState(false)
  const [settled, setSettled] = useState(answered)
  // While drawing, so the page never sees an answer without the group.
  if (answered && !settled) {
    setSettled(true)
    if (firstAtOnce && any) setOpen(true)
  }
  useEffect(() => {
    if (!any) {
      // Only an open one: a late "close" from the first draw would shut what an early answer has just opened.
      if (open) setOpen(false)
      return
    }
    if (open) return
    const atTop = () => {
      if (pageScrollTop() > TOP_PX) return false
      setMoves(true)
      setOpen(true)
      return true
    }
    if (atTop()) return
    return onPageScroll(atTop)
  }, [any, open])
  return { open: open && any, moves }
}

/** Opens to its height and closes from it, so the page below slides instead of jumping. */
function Fold({ moves, closing, children }: { moves: boolean; closing: boolean; children: ReactNode }) {
  const ref = useRef<HTMLDivElement>(null)
  const [enters] = useState(moves)
  useLayoutEffect(() => {
    const el = ref.current
    if (!el || !(enters || closing) || reduceMotion()) return
    const height = `${el.offsetHeight}px`
    el.style.overflow = 'clip'
    const run = el.animate(
      closing ? { height: [height, '0px'], opacity: ['1', '0'] } : { height: ['0px', height], opacity: ['0', '1'] },
      { duration: pacedMs(closing ? DUR.fast : DUR.slide), easing: EASE_MOVE_CSS, fill: closing ? 'forwards' : 'none' },
    )
    run.onfinish = () => {
      if (!closing) el.style.overflow = ''
    }
    return () => {
      run.cancel()
      el.style.overflow = ''
    }
  }, [closing, enters])
  return (
    <div ref={ref} className="needs-group">
      {children}
    </div>
  )
}

/** What is stuck and waits for this person. Draws nothing when nothing is. */
export function NeedsYouGroup({
  area,
  renderEnd,
  renderBelow,
  onEntries,
  action,
  firstAtOnce = false,
}: {
  /** 'all' is Notifications: the one page that isn't about one area. */
  area: NeedsYouArea | 'all'
  /** What stands at the end of a row, by entry. */
  renderEnd?: (entry: NeedsYouEntry) => ReactNode
  renderBelow?: (entry: NeedsYouEntry) => ReactNode
  /** Tells the page how many it shows, so the page can leave out the same thing further down. */
  onEntries?: (entries: NeedsYouEntry[]) => void
  /** At the far end of the heading. */
  action?: ReactNode
  /** For a page that keeps the group's place while it loads: a reload further down needn't wait for the top. */
  firstAtOnce?: boolean
}): ReactNode {
  const { t } = useLingui()
  const { data, error } = useNeedsYou(area === 'all' ? undefined : area)
  const words = useNeedsYouWords()
  const phone = usePhoneWidth()
  const { run, running, windows } = useNeedsYouActions()
  const listRef = useRef<HTMLDivElement>(null)
  const [showAll, setShowAll] = useState(false)
  const [showWaiting, setShowWaiting] = useState(false)

  useEffect(() => {
    if (error) console.error('Could not read what needs someone', error)
  }, [error])

  const entries = useMemo(() => data?.filter((entry) => entry.kind !== OWN_FORM[area]) ?? NONE, [data, area])
  const stuck = useMemo(() => entries.filter((entry) => !entry.retryAt), [entries])
  const waiting = useMemo(() => entries.filter((entry) => entry.retryAt), [entries])

  // What waits by itself doesn't open the group: it needs nobody, and the queue says so on each row.
  const present = useLastExit(stuck.length, true)
  const answered = data !== undefined
  const { open, moves } = useOpening(present, answered, firstAtOnce)
  const drawn = open ? entries : NONE
  useEffect(() => {
    if (answered) onEntries?.(drawn)
  }, [answered, drawn, onEntries])

  const most = area === 'all' ? (phone ? MOST_OF_ALL_ON_A_PHONE : MOST_OF_ALL) : MOST
  const hidden = stuck.length - most
  const shown = [...(showAll ? stuck : stuck.slice(0, most)), ...(showWaiting ? waiting : NONE)]
  const order = shown.map((entry) => entry.id).join(' ')

  const row = (entry: NeedsYouEntry) => {
    const text = describeNeedsYou(entry, words)
    const [action, second] = text.buttons.map(({ label, action: call }) =>
      call.code === 'open'
        ? { label, to: call.args.path }
        : { label, onClick: () => run(entry, call, text.title), loading: running(entry, call) },
    )
    return (
      <NeedsYouRow
        key={entry.id}
        reflowId={needsRowId(entry)}
        icon={text.icon}
        tone={text.tone}
        covers={text.covers ? entry.examples : undefined}
        title={text.title}
        reason={text.reason}
        action={action}
        second={second}
        end={renderEnd?.(entry)}
        below={renderBelow?.(entry)}
      />
    )
  }

  return (
    <>
      {open && (
        <Fold moves={moves} closing={stuck.length === 0}>
          <SectionHeader
            icon={IconAlertTriangle}
            title={t`Needs you`}
            count={stuck.length > 0 ? stuck.length : undefined}
            action={action}
          />
          <Panel p={0} className="needs-panel">
            <div ref={listRef}>
              <Reflow within={listRef} kind="row" order={order}>
                <div role="list" className="needs-list">
                  {shown.filter((entry) => !entry.retryAt).map(row)}
                </div>
                {hidden > 0 && (
                  <UnstyledButton
                    className="needs-more"
                    data-reflow="needs-more:stuck"
                    aria-expanded={showAll}
                    onClick={() => setShowAll(!showAll)}
                  >
                    {showAll
                      ? t`Show fewer`
                      : area === 'all'
                        ? t`Show all`
                        : plural(hidden, { one: 'Show # more', other: 'Show # more' })}
                    <IconChevronDown size={16} aria-hidden />
                  </UnstyledButton>
                )}
                {waiting.length > 0 && (
                  <>
                    <UnstyledButton
                      className="needs-more"
                      data-reflow="needs-more:waiting"
                      aria-expanded={showWaiting}
                      onClick={() => setShowWaiting(!showWaiting)}
                    >
                      {plural(waiting.length, { one: '# source tries again by itself', other: '# sources try again by themselves' })}
                      <IconChevronDown size={16} aria-hidden />
                    </UnstyledButton>
                    {showWaiting && (
                      <div role="list" className="needs-list">
                        {waiting.map(row)}
                      </div>
                    )}
                  </>
                )}
              </Reflow>
            </div>
          </Panel>
        </Fold>
      )}
      {windows}
    </>
  )
}
