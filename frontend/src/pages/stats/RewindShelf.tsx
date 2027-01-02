import '../../styles/rewind-shelf.css'
import { useCallback, useEffect, useRef, useState } from 'react'
import { Loader, UnstyledButton } from '@mantine/core'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { useSearchParams } from 'react-router-dom'
import {
  useFetchRewind,
  useRewindPlayed,
  useRewindShelf,
  useSaveRewindCard,
  type RewindDto,
  type RewindShelfItemDto,
} from '../../api/rewind'
import { LazyOverlay } from '../../components/LazyOverlay'
import { Rail } from '../../components/ui/Rail'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { formatLongMonthYear, monthName } from '../../format'
import { coverSrcSet, smallCoverUrl } from '../../lib/coverSrcSet'
import { IconPlayerPlay } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { fadeInImage } from '../../lib/useImageReveal'
import { LazyRewind } from '../rewind/LazyRewind'

type Period = Pick<RewindShelfItemDto, 'year' | 'month'>

/** Below this a month has no page of its own to show. The shelf leaves those out; a link can still ask for one. */
const MONTH_CHAPTERS = 10

const keyOf = ({ year, month }: Period) => (month === null ? `${year}` : `${year}-${String(month).padStart(2, '0')}`)

/** The other way round, for `?rewind=2026-11` or `?rewind=2026` in the address. */
function periodOf(key: string): Period | null {
  const [, year, month] = /^(\d{4})(?:-(0[1-9]|1[0-2]))?$/.exec(key) ?? []
  return year ? { year: Number(year), month: month ? Number(month) : null } : null
}

/** "November", with its year once that is over. */
function periodName({ year, month }: Period): string {
  if (month === null) return String(year)
  return year === new Date().getFullYear() ? monthName(month) : formatLongMonthYear(year, month)
}

/**
 * Every year and finished month there is a Rewind of, and the player for them. The inbox opens one
 * through the address, which is always the caller's own.
 */
export function RewindShelf({ userId }: { userId?: number }) {
  const { t } = useLingui()
  const { data: shelf } = useRewindShelf(userId)
  const fetchRewind = useFetchRewind()
  const saveYear = useSaveRewindCard()
  const played = useRewindPlayed()
  const [params, setParams] = useSearchParams()
  /** The card that was pressed, until its Rewind stands on the screen. */
  const [waiting, setWaiting] = useState<string | null>(null)
  const [playing, setPlaying] = useState<{ data: RewindDto; own: boolean; card: boolean } | null>(null)
  const cards = useRef(new Map<string, HTMLButtonElement>())
  const last = useRef<string | null>(null)

  const play = useCallback(
    async (period: Period, reader: number | undefined, card: boolean) => {
      const key = keyOf(period)
      last.current = key
      setWaiting(key)
      LazyRewind.preload()
      // The query cache already says so when it fails.
      const data = await fetchRewind(period, reader).catch(() => null)
      // Another one was asked for meanwhile, or the page was left.
      if (last.current !== key) return
      const chapters = data?.reads.reduce((sum, read) => sum + read[3], 0) ?? 0
      if (data && chapters >= (period.month === null ? 1 : MONTH_CHAPTERS)) {
        setPlaying({ data, own: reader === undefined, card })
        return
      }
      setWaiting(null)
      const name = periodName(period)
      if (data) notifications.show({ message: t`You didn't read enough in ${name} for a Rewind` })
    },
    [fetchRewind, t],
  )
  useEffect(
    () => () => {
      last.current = null
    },
    [],
  )

  const asked = params.get('rewind')
  useEffect(() => {
    if (asked === null) return
    // Out of the address again, so neither Back nor a reload plays it a second time.
    setParams(
      (now) => {
        const next = new URLSearchParams(now)
        next.delete('rewind')
        return next
      },
      { replace: true },
    )
    const period = periodOf(asked)
    if (period) void play(period, undefined, false)
  }, [asked, setParams, play])

  const close = () => {
    setPlaying(null)
    setWaiting(null)
  }
  const pressed = () => (playing?.card ? cards.current.get(keyOf(playing.data)) : undefined)

  return (
    <>
      <LazyOverlay
        open={playing !== null}
        onFailed={() => {
          LazyRewind.reset()
          close()
        }}
      >
        {() => {
          if (!playing) return null
          const { data, own } = playing
          return (
            <LazyRewind
              key={keyOf(data)}
              data={data}
              back="stats"
              origin={{
                rect: () => pressed()?.getBoundingClientRect() ?? null,
                radius: parseFloat(getComputedStyle(pressed() ?? document.documentElement).borderTopLeftRadius) || 0,
                opener: () => pressed() ?? null,
              }}
              onReady={() => setWaiting(null)}
              onLeave={(page, watched) => {
                if (!own) return
                played.mutate({ year: data.year, month: data.month })
                if (data.month === null) {
                  saveYear.mutate({ year: data.year, page: page ?? undefined, watched: watched || undefined })
                }
              }}
              onClosed={close}
            />
          )
        }}
      </LazyOverlay>
      {!!shelf?.length && (
        <section className="rewind-shelf">
          <SectionHeader icon={IconPlayerPlay} title={t`Rewinds`} />
          <Rail>
            {shelf.map((item) => {
              const key = keyOf(item)
              return (
                <div key={key} className="discover-rail-item">
                  <RewindCard
                    ref={(node) => {
                      if (node) cards.current.set(key, node)
                      else cards.current.delete(key)
                    }}
                    item={item}
                    waiting={waiting === key}
                    onPlay={() => {
                      if (waiting === null) void play(item, userId, true)
                    }}
                  />
                </div>
              )
            })}
          </Rail>
        </section>
      )}
    </>
  )
}

function RewindCard({
  ref,
  item,
  waiting,
  onPlay,
}: {
  ref: (node: HTMLButtonElement | null) => void
  item: RewindShelfItemDto
  waiting: boolean
  onPlay: () => void
}) {
  const { chapters, covers } = item
  return (
    <UnstyledButton ref={ref} className="rewind-tile" aria-busy={waiting || undefined} onClick={onPlay}>
      <span className="rewind-tile-covers" data-count={covers.length} aria-hidden>
        {covers.map((url) => (
          <img
            {...fadeInImage}
            key={url}
            src={smallCoverUrl(url)}
            srcSet={coverSrcSet(url)}
            sizes={covers.length === 1 ? '208px' : '104px'}
            alt=""
            loading="lazy"
            decoding="async"
          />
        ))}
        {!covers.length && <IconPlayerPlay size={32} />}
        {waiting && (
          <span className="rewind-tile-wait">
            <Loader size="sm" color="var(--on-art-ink)" />
          </span>
        )}
      </span>
      <span className="rewind-tile-words">
        <span className="rewind-tile-name">{periodName(item)}</span>
        <span className="rewind-tile-count">
          {item.running ? (
            <Plural value={chapters} one="# chapter so far" other="# chapters so far" />
          ) : (
            <Plural value={chapters} one="# chapter" other="# chapters" />
          )}
        </span>
      </span>
      {item.new && (
        <span className="rewind-tile-new">
          <Trans>New</Trans>
        </span>
      )}
    </UnstyledButton>
  )
}
