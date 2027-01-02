import { useState, type CSSProperties, type KeyboardEvent, type Ref } from 'react'
import { ActionIcon, Button, Skeleton } from '@mantine/core'
import { Link } from 'react-router-dom'
import { useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import {
  useReadingDay,
  type ReadingDayDetailDto,
  type ReadingDayNoteDto,
  type ReadingDaySeriesDto,
} from '../../../api/stats'
import NoteBody from '../../../components/notes/NoteBody'
import { listState } from '../../../components/ui/ListState'
import { SkeletonSwap } from '../../../components/ui/SkeletonSwap'
import { chapterLabel, formatLongBucket, formatTimeSpent } from '../../../format'
import { IconChevronLeft, IconChevronRight, IconNote } from '../../../lib/icons'
import { StatsCover } from '../StatsCover'
import { StatsFailed } from '../StatsFailed'
import { DayHours } from './DayHours'
import { dayFigures } from './days'
import { DAY_PANEL_ID } from './openDay'

/** Three rows of four. A day with more offers the rest. */
const COVERS_FIRST = 12

function DayCover({ series }: { series: ReadingDaySeriesDto }) {
  const { t } = useLingui()
  const { chapters, seconds, seriesId, title, coverUrl } = series
  const time = seconds > 0 ? formatTimeSpent(seconds) : undefined
  const figures = {
    seriesId,
    title,
    coverUrl,
    big: chapters > 0 ? t`${chapters} ch.` : time,
    small: chapters > 0 ? time : undefined,
    sizes: '130px',
  }
  return seriesId === null ? <StatsCover {...figures} /> : <StatsCover {...figures} to={`/series/${seriesId}`} />
}

function DayNote({ note }: { note: ReadingDayNoteDto }) {
  const { t } = useLingui()
  const { volume } = note
  const chapter =
    note.chapterNumber !== null
      ? chapterLabel(note.chapterNumber)
      : volume !== null
        ? t`Vol. ${volume}`
        : note.chapterTitle
  const page = note.page === null ? null : note.page + 1
  return (
    <li className="diary-note">
      <IconNote size={16} aria-hidden />
      <div>
        <div className="diary-note-on">
          <Link to={`/series/${note.seriesId}`} className="stats-series-link">
            {note.seriesTitle}
          </Link>
          {chapter && <span>{chapter}</span>}
          {page !== null && <span>{t`Page ${page}`}</span>}
        </div>
        <NoteBody text={note.text} />
      </div>
    </li>
  )
}

function DayContent({ day, nearest, onOpen }: { day: ReadingDayDetailDto; nearest?: string; onOpen: (date: string) => void }) {
  const { t } = useLingui()
  const [all, setAll] = useState(false)
  const count = day.series.length
  const nearestLabel = nearest && formatLongBucket(nearest)
  return (
    <>
      <DayHours hours={day.hours} />
      {count > 0 ? (
        <div className="diary-covers">
          {day.series.slice(0, all ? undefined : COVERS_FIRST).map((s, i) => (
            <DayCover key={s.seriesId ?? `${s.title}${i}`} series={s} />
          ))}
        </div>
      ) : (
        nearest && (
          <Button variant="default" size="xs" onClick={() => onOpen(nearest)}>
            {t`Go to ${nearestLabel}`}
          </Button>
        )
      )}
      {count > COVERS_FIRST && !all && (
        <Button variant="subtle" size="xs" mt="xs" onClick={() => setAll(true)}>
          {plural(count, { one: 'Show all #', other: 'Show all #' })}
        </Button>
      )}
      {day.notes.length > 0 && (
        <ul className="diary-notes" aria-label={t`Notes`}>
          {day.notes.map((note) => (
            <DayNote key={note.id} note={note} />
          ))}
        </ul>
      )}
    </>
  )
}

/**
 * One day of the diary: when, how much and what was read, and the reader's notes. The day before stays
 * on screen until the next one is here. The arrows, and the arrow keys anywhere inside, go to the
 * reading days beside it.
 */
export function DayPanel({
  day,
  userId,
  before,
  after,
  nearest,
  biggest,
  onOpen,
  onLeave,
  ref,
}: {
  day: string
  userId?: number
  before?: string
  after?: string
  nearest?: string
  /** The reader's biggest day. */
  biggest?: string
  onOpen: (date: string) => void
  /** Escape: back to what opened the day. */
  onLeave: () => void
  ref?: Ref<HTMLElement>
}) {
  const { t } = useLingui()
  const query = useReadingDay(day, userId)
  const { data } = query
  const phase = listState(query)
  const failed = data === undefined && (phase === 'error' || phase === 'offline')
  const shown = data?.date ?? day

  const [turn, setTurn] = useState({ shown, side: 0 })
  if (shown !== turn.shown) setTurn({ shown, side: shown < turn.shown ? -1 : 1 })

  const onKeyDown = (e: KeyboardEvent<HTMLElement>) => {
    if (e.key === 'Escape') {
      e.stopPropagation()
      onLeave()
      return
    }
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return
    e.preventDefault()
    const back = (e.key === 'ArrowLeft') !== (getComputedStyle(e.currentTarget).direction === 'rtl')
    const to = back ? before : after
    if (to) onOpen(to)
  }

  const step = (to: string | undefined, label: string, icon: typeof IconChevronLeft) => {
    const Icon = icon
    return (
      <ActionIcon
        variant="subtle"
        className="diary-step"
        aria-label={label}
        data-tip={label}
        // Not `disabled`, which would drop the focus of whoever just pressed it on the last day.
        aria-disabled={to === undefined || undefined}
        data-disabled={to === undefined || undefined}
        onClick={() => to && onOpen(to)}
      >
        <Icon size={18} />
      </ActionIcon>
    )
  }

  const figures = data && dayFigures(data)
  return (
    <section
      ref={ref}
      id={DAY_PANEL_ID}
      className="diary-day"
      tabIndex={-1}
      aria-label={t`Reading day`}
      aria-busy={query.isPlaceholderData || undefined}
      onKeyDown={onKeyDown}
    >
      <div className="diary-day-head">
        {step(before, t`Previous reading day`, IconChevronLeft)}
        <div aria-live="polite">
          <h4 className="diary-day-title">{formatLongBucket(shown)}</h4>
          <p className="diary-day-figures">
            {data ? figures || t`Nothing read` : failed ? null : <Skeleton component="span" display="inline-block" h="0.8em" w="60%" />}
            {data && figures && biggest === shown && (
              <>
                {'. '}
                <em>{userId === undefined ? t`Your biggest day` : t`Biggest day`}</em>
              </>
            )}
          </p>
        </div>
        {step(after, t`Next reading day`, IconChevronRight)}
      </div>
      {failed ? (
        <StatsFailed inCard title={t`Couldn't load this day`} query={query} />
      ) : (
        <SkeletonSwap loading={!data} on={shown} skeleton={<DaySkeleton />}>
          {data && (
            <div
              key={shown}
              className={turn.side === 0 ? undefined : 'mv-step'}
              style={{ '--side': turn.side } as CSSProperties}
            >
              <DayContent day={data} nearest={nearest} onOpen={onOpen} />
            </div>
          )}
        </SkeletonSwap>
      )}
    </section>
  )
}

function DaySkeleton() {
  return (
    <div aria-hidden>
      <Skeleton h={78} mb="md" />
      <div className="diary-covers">
        {[0, 1, 2, 3].map((i) => (
          <Skeleton key={i} style={{ aspectRatio: '2 / 3' }} />
        ))}
      </div>
    </div>
  )
}
