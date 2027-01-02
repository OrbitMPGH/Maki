import { useLayoutEffect, useRef, useState, type CSSProperties } from 'react'
import { Link } from 'react-router-dom'
import { Button, Text, UnstyledButton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import type { BehaviourSeries } from '../../../api/hooks'
import { Menu } from '../../../components/ui/Menu'
import { Thumb } from '../../../components/ui/Thumb'
import { formatPercent } from '../../../format'
import { smallCoverUrl } from '../../../lib/coverSrcSet'
import { IconBook } from '../../../lib/icons'
import { fadeInImage } from '../../../lib/useImageReveal'
import { useOpenNextChapter } from '../../stats/useOpenNextChapter'
import { placeCovers, pointAt } from './placeCovers'

/** Fewer stopped series than this say more as covers with their numbers than spread over a line. */
const MIN_FOR_LINE = 3

const CLOSEST = 3

/** The label under the midpoint takes a line of its own this close to the word at either end, in px. */
const LABEL_ROOM = 120

/** A width narrower than this gets the smaller covers. */
const NARROW = 480

const chaptersLeft = (left: number) => plural(left, { one: '# chapter left', other: '# chapters left' })

/** "Title, stopped 57% in, 13 chapters left", for the tip and for a screen reader. */
function useSpoken() {
  const { t } = useLingui()
  return ({ title, measure, chaptersLeft: left = 0 }: BehaviourSeries) => {
    const stopped = formatPercent(measure)
    if (left === 0) return t`${title}, stopped ${stopped} in`
    const rest = chaptersLeft(left)
    return t`${title}, stopped ${stopped} in, ${rest}`
  }
}

function CoverImage({ url }: { url: string | null }) {
  return (
    <span className="taste-cover">
      {url && <img {...fadeInImage} src={smallCoverUrl(url)} alt="" loading="lazy" decoding="async" />}
    </span>
  )
}

/** Series left at the same point: the first one's cover with how many are behind it, and all of them in a menu. */
function Stack({ items, style }: { items: BehaviourSeries[]; style: CSSProperties }) {
  const { t } = useLingui()
  const [first] = items
  const more = items.length - 1
  const title = first.title
  const others = plural(more, { one: `${title} and # more series`, other: `${title} and # more series` })
  return (
    <Menu sheetTitle={t`Stopped around here`} position="top" withinPortal>
      <Menu.Target>
        <UnstyledButton className="taste-stop" style={style} aria-label={others} data-tip={others}>
          <CoverImage url={first.coverUrl} />
          <span className="taste-stop-more tnum">+{more}</span>
        </UnstyledButton>
      </Menu.Target>
      <Menu.Dropdown>
        {items.map((item) => (
          <Menu.Item
            key={item.seriesId}
            component={Link}
            to={`/series/${item.seriesId}`}
            leftSection={<Thumb src={item.coverUrl} size="sm" />}
            rightSection={<span className="taste-stop-share tnum">{formatPercent(item.measure)}</span>}
          >
            {item.title}
          </Menu.Item>
        ))}
      </Menu.Dropdown>
    </Menu>
  )
}

function StopLine({ items, median }: { items: BehaviourSeries[]; median: number }) {
  const { t } = useLingui()
  const spoken = useSpoken()
  const ref = useRef<HTMLDivElement>(null)
  const [width, setWidth] = useState(0)
  useLayoutEffect(() => {
    const line = ref.current
    if (!line) return
    // A page kept in the background measures 0.
    const measure = () => {
      if (line.clientWidth > 0) setWidth(line.clientWidth)
    }
    measure()
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(measure)
    observer.observe(line)
    return () => observer.disconnect()
  }, [])

  const cover = width < NARROW ? 44 : 56
  const placed = width > 0 ? placeCovers(items, width, cover) : []
  const rows = Math.max(1, ...placed.map((p) => p.row + 1))
  const mid = pointAt(median, width, cover) + cover / 2
  const edge = mid < LABEL_ROOM / 2 ? 'start' : mid > width - LABEL_ROOM / 2 ? 'end' : undefined
  return (
    <div className="taste-stops" style={{ '--cover': `${cover}px`, '--rows': rows } as CSSProperties}>
      <div ref={ref} className="taste-stops-line" role="group" aria-label={t`Where you stop in series you did not finish`}>
        {width > 0 && <span className="taste-stops-mid" style={{ insetInlineStart: mid }} aria-hidden />}
        {placed.map(({ items: here, x, row }) => {
          const style = { insetInlineStart: x, '--row': row } as CSSProperties
          const [item] = here
          if (here.length > 1) return <Stack key={item.seriesId} items={here} style={style} />
          const label = spoken(item)
          return (
            <Link
              key={item.seriesId}
              to={`/series/${item.seriesId}`}
              className="taste-stop"
              style={style}
              aria-label={label}
              data-tip={label}
            >
              <CoverImage url={item.coverUrl} />
            </Link>
          )
        })}
      </div>
      <div className="taste-stops-axis" data-low={mid < LABEL_ROOM || mid > width - LABEL_ROOM || undefined}>
        <span>
          <Trans>Start</Trans>
        </span>
        {width > 0 && (
          <span
            className="taste-stops-mid-label"
            data-edge={edge}
            style={edge ? undefined : { insetInlineStart: mid }}
          >
            <Trans>Your midpoint</Trans>
          </span>
        )}
        <span>
          <Trans>Caught up</Trans>
        </span>
      </div>
    </div>
  )
}

/** One or two stopped series, with their numbers beside them. */
function FewStops({ items }: { items: BehaviourSeries[] }) {
  return (
    <ul className="taste-few">
      {items.map((item) => {
        const stopped = formatPercent(item.measure)
        return (
          <li key={item.seriesId}>
            <Link to={`/series/${item.seriesId}`} className="taste-few-item">
              <CoverImage url={item.coverUrl} />
              <span className="taste-few-text">
                <span className="taste-few-title">{item.title}</span>
                <span>
                  <Trans>{stopped} in</Trans>
                </span>
                {!!item.chaptersLeft && <span>{chaptersLeft(item.chaptersLeft)}</span>}
              </span>
            </Link>
          </li>
        )
      })}
    </ul>
  )
}

/**
 * The series the reader stopped, each cover at the point it was left, and under them the ones with the
 * least left to read. A dropped one is on the line but not among those to pick back up.
 */
export function StopPoints({
  quiet,
  dropped,
  median,
}: {
  quiet: BehaviourSeries[]
  dropped: BehaviourSeries[]
  median: number
}) {
  const { openNext, waiting } = useOpenNextChapter()
  const items = [...quiet, ...dropped]
  const few = items.length < MIN_FOR_LINE
  const closest = quiet
    .filter((item) => !!item.chaptersLeft)
    .sort((a, b) => a.chaptersLeft! - b.chaptersLeft! || b.measure - a.measure)
    .slice(0, CLOSEST)
  if (items.length === 0) return null
  return (
    <>
      {few ? <FewStops items={items} /> : <StopLine items={items} median={median} />}
      {closest.length > 0 && (
        <div className="taste-closest" data-bare={few || undefined}>
          {!few && (
            <>
              <Text size="sm" fw={600} component="h4">
                <Trans>Closest to done</Trans>
              </Text>
              <ul className="taste-closest-list">
                {closest.map((item) => (
                  <li key={item.seriesId}>
                    <Link
                      to={`/series/${item.seriesId}`}
                      className="taste-closest-item"
                      data-tip={item.title}
                      aria-label={`${item.title}, ${chaptersLeft(item.chaptersLeft!)}`}
                    >
                      <CoverImage url={item.coverUrl} />
                      <span>{chaptersLeft(item.chaptersLeft!)}</span>
                    </Link>
                  </li>
                ))}
              </ul>
            </>
          )}
          <Button
            variant="default"
            size="compact-md"
            leftSection={<IconBook size={16} />}
            data-tip={closest[0].title}
            loading={waiting !== null}
            onClick={() => void openNext(closest[0].seriesId)}
          >
            <Trans>Pick one back up</Trans>
          </Button>
        </div>
      )}
    </>
  )
}
