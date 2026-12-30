import '../../styles/rewind-dark.css'
import { useEffect, useRef, useState } from 'react'
import { Button } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useRewind, useRewindCard, useSaveRewindCard } from '../../api/rewind'
import { IconPlayerPlayFilled } from '../../lib/icons'
import { notifications } from '../../lib/toast'
import { LazyRewind } from '../../pages/rewind/LazyRewind'
import type { Still } from '../../pages/rewind/still'
import { IconBrandMark } from '../IconBrandMark'
import { LazyOverlay } from '../LazyOverlay'

/** How long the covers have been drifting when they are first seen, in seconds. */
const FIRST_SEEN = 6

/** Around New Year, Home offers the year that is ending. The card stays until it is put away or the year was watched. */
export function RewindCard({ enabled }: { enabled: boolean }) {
  const { t } = useLingui()
  // list-state: an offer, so there is nothing to say while it loads or when it fails
  const { data: card } = useRewindCard(enabled)
  const save = useSaveRewindCard()
  const [away, setAway] = useState(false)
  // Watching it ends the offer, but not under the reader's hands: it goes with the next visit.
  const [played, setPlayed] = useState(false)
  if (!card || away || !(card.show || played)) return null

  const { year } = card
  const hide = () => {
    setAway(true)
    save.mutate({ year, hidden: true })
    notifications.undo({
      autoClose: 8000,
      name: t`Rewind ${year}`,
      icon: IconPlayerPlayFilled,
      did: t`Hidden from Home. It stays on the Stats page`,
      onUndo: () => {
        setAway(false)
        setPlayed(true)
        return save.mutateAsync({ year, hidden: false })
      },
    })
  }
  return (
    <Offer
      key={year}
      year={year}
      watched={card.watched}
      page={card.page}
      onHide={hide}
      onLeave={(page, watched) => {
        setPlayed(true)
        save.mutate({ year, page: page ?? undefined, watched: watched || undefined })
      }}
    />
  )
}

interface OfferProps {
  year: number
  watched: boolean
  /** The page to go on with. */
  page: string | null
  onHide: () => void
  onLeave: (page: string | null, watched: boolean) => void
}

function Offer({ year, watched, page, onHide, onLeave }: OfferProps) {
  const { t } = useLingui()
  const slot = useRef<HTMLDivElement>(null)
  const words = useRef<HTMLDivElement>(null)
  const play = useRef<HTMLButtonElement>(null)
  const mark = useRef<HTMLSpanElement>(null)
  const still = useRef<Still | null>(null)
  const { data, isLoadingError, refetch } = useRewind(year)
  const [wanted, setWanted] = useState(false)
  const [ready, setReady] = useState(false)

  // The window shows the same wall of covers Rewind begins with, drawn once for the place it is in.
  useEffect(() => {
    const host = slot.current
    if (!host || !data) return
    const quit = new AbortController()
    let timer = 0
    const draw = () => {
      const { width, height } = host.getBoundingClientRect()
      const was = still.current?.view
      const same =
        was && was.w === document.documentElement.clientWidth && Math.abs(was.rect.width - width) < 1 && Math.abs(was.rect.height - height) < 1
      if (same || !width) return
      const ninja = mark.current?.firstElementChild
      import('../../pages/rewind/still')
        .then(({ drawStill }) =>
          drawStill(host, data, {
            ninja: ninja ? new XMLSerializer().serializeToString(ninja) : '',
            time: was?.time ?? FIRST_SEEN,
            signal: quit.signal,
          }),
        )
        .then((next) => {
          if (!next || quit.signal.aborted) return
          still.current = next
          host.replaceChildren(next.canvas)
          host.dataset.drawn = ''
        })
        // The words stand on their own without it.
        .catch(() => {})
    }
    const watch = new ResizeObserver(() => {
      clearTimeout(timer)
      timer = window.setTimeout(draw, still.current ? 200 : 0)
    })
    watch.observe(host)
    return () => {
      quit.abort()
      clearTimeout(timer)
      watch.disconnect()
    }
  }, [data])

  const close = () => {
    setWanted(false)
    setReady(false)
  }
  const start = () => {
    if (wanted) return
    if (isLoadingError) void refetch()
    setWanted(true)
  }
  if (wanted && isLoadingError) close()
  // Every read of the year can be gone since the card was offered, and Rewind has nothing to show without one.
  if (data?.reads.length === 0) return null

  return (
    <section
      className="rewind-card rewind-dark"
      aria-label={t`Rewind ${year}`}
      onClick={(e) => {
        if (!(e.target as Element).closest('button')) start()
      }}
      onPointerEnter={() => LazyRewind.preload()}
    >
      <div ref={slot} className="rewind-card-art" aria-hidden />
      <span ref={mark} hidden>
        <IconBrandMark mood="pleased" size={256} />
      </span>
      <div ref={words} className="rewind-card-words rewind-dark">
        <h2>{watched ? <Trans>That was your {year}</Trans> : <Trans>Your {year} is ready</Trans>}</h2>
        <p>{watched ? <Trans>It stays on the Stats page.</Trans> : <Trans>Everything you read, told in two minutes.</Trans>}</p>
        <div>
          <Button ref={play} loading={wanted && !ready} leftSection={<IconPlayerPlayFilled size={16} />} onClick={start}>
            {watched ? <Trans>Watch again</Trans> : page ? <Trans>Keep watching</Trans> : <Trans>Play Rewind</Trans>}
          </Button>
          <Button variant="default" onClick={onHide}>
            {watched ? <Trans>Hide</Trans> : <Trans>Not now</Trans>}
          </Button>
        </div>
      </div>
      <LazyOverlay
        open={wanted && data !== undefined}
        onFailed={() => {
          LazyRewind.reset()
          close()
        }}
      >
        {() =>
          wanted && data ? (
            <LazyRewind
              data={data}
              back="home"
              startAt={watched ? null : page}
              origin={{
                rect: () => slot.current?.getBoundingClientRect() ?? null,
                radius: slot.current ? parseFloat(getComputedStyle(slot.current).borderTopLeftRadius) : 0,
                opener: () => play.current,
                view: still.current?.view,
                front: () => words.current,
                done: (canvas, rect, view) => {
                  const own = still.current
                  const g = own?.canvas.getContext('2d')
                  if (!own || !g) return
                  const k = canvas.width / view.w
                  const { width, height } = own.canvas
                  g.clearRect(0, 0, width, height)
                  g.drawImage(canvas, rect.left * k, rect.top * k, rect.width * k, rect.height * k, 0, 0, width, height)
                  own.view = view
                },
              }}
              onReady={() => setReady(true)}
              onLeave={onLeave}
              onClosed={close}
            />
          ) : null
        }
      </LazyOverlay>
    </section>
  )
}
