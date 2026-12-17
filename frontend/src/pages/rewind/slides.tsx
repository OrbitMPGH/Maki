import { useEffect, useLayoutEffect, useRef, useState, type ReactNode } from 'react'
import { Group, SimpleGrid, Stack, Text } from '@mantine/core'
import { useReduceMotion } from '../../lib/a11yPrefs'
import { CINEMATIC, EASE_CSS, pacedMs } from '../../lib/motion'
import { Trans, Plural } from '@lingui/react/macro'
import { i18n } from '@lingui/core'
import { plural, t as now } from '@lingui/core/macro'
import type { ActivityStats } from '../../api/hooks'
import { formatNumber, formatTimeSpent, monthName } from '../../format'
import { GENRE_LABELS } from '../../components/CatalogueFilters'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { useLabel } from '../../i18n-context'
import { IconBrandMark } from '../../components/IconBrandMark'
import { TagChip, TagChips } from '../../components/ui/TagChip'
import { fadeInImage } from '../../lib/useImageReveal'

/** Staggered fade-up wrapper used by every slide; collapses to instant cuts under reduced motion. */
function Reveal({ children, delay = 0 }: { children: ReactNode; delay?: number }) {
  const reduced = useReduceMotion()
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const el = ref.current
    if (reduced || !el || typeof el.animate !== 'function') return
    const anim = el.animate(
      [
        { opacity: 0, transform: 'translateY(26px)' },
        { opacity: 1, transform: 'translateY(0)' },
      ],
      {
        delay: pacedMs(delay),
        duration: pacedMs(CINEMATIC.fade),
        easing: EASE_CSS,
        fill: 'backwards',
      },
    )
    return () => anim.cancel()
  }, [delay, reduced])
  return <div ref={ref}>{children}</div>
}

// Fast-out ease matching `--ease` (`cubic-bezier(0.16, 1, 0.3, 1)`).
function easeOutExpoish(t: number): number {
  return t >= 1 ? 1 : 1 - (1 - t) ** 4
}

function useCountUp(target: number): number {
  const reduced = useReduceMotion()
  const [value, setValue] = useState(reduced ? target : 0)
  useEffect(() => {
    if (reduced) {
      setValue(target)
      return
    }
    const duration = pacedMs(CINEMATIC.countUp)
    if (duration <= 0) {
      setValue(target)
      return
    }
    let frame = 0
    const start = performance.now()
    const step = (now: number) => {
      const progress = Math.min(1, (now - start) / duration)
      setValue(Math.round(target * easeOutExpoish(progress)))
      if (progress < 1) frame = requestAnimationFrame(step)
    }
    frame = requestAnimationFrame(step)
    return () => cancelAnimationFrame(frame)
  }, [target, reduced])
  return value
}

function BigNumber({ value, suffix }: { value: number; suffix: ReactNode }) {
  const shown = useCountUp(value)
  return (
    <div>
      <Text className="rewind-big-number tnum">{formatNumber(shown)}</Text>
      <Text className="rewind-big-suffix">{suffix}</Text>
    </div>
  )
}

/** Genre names are wire values matched against the central `GENRE_LABELS` table; a tag has no such
 * table and is rendered as-is, same split as `TasteTab`'s composition cards. */
function GenreLabel({ name }: { name: string }) {
  const renderLabel = useLabel()
  return <>{renderLabel(GENRE_LABELS[name] ?? name)}</>
}

/** The sharp cover over a slide's blurred one: the series-page arrangement, centred. */
function Poster({ url, delay = 0 }: { url: string | null; delay?: number }) {
  if (!url) return null
  return (
    <Reveal delay={delay}>
      <img {...fadeInImage} className="rewind-poster" src={url} alt="" />
    </Reveal>
  )
}

/**
 * A handful of covers fanned like a hand of cards, for slides about several series at once. With
 * one cover to show it stands alone, as the poster a slide about one series has.
 */
function CoverFan({ urls, muted }: { urls: (string | null)[]; muted?: boolean }) {
  const shown = [...new Set(urls.filter((u): u is string => !!u))].slice(0, 5)
  if (shown.length === 0) return null
  if (shown.length === 1) {
    return <img {...fadeInImage} className="rewind-poster" data-muted={muted || undefined} src={shown[0]} alt="" />
  }
  const mid = (shown.length - 1) / 2
  // Fewer cards fan wider, or two of them overlap into what reads as one book.
  const step = shown.length <= 3 ? 9 : 6
  return (
    <div className="rewind-fan" data-muted={muted || undefined} aria-hidden>
      {shown.map((url, i) => (
        <img
          key={url}
          src={smallCoverUrl(url)}
          alt=""
          loading="lazy"
          decoding="async"
          style={{
            transform: `rotate(${(i - mid) * step}deg) translateY(${Math.abs(i - mid) * 8}px)`,
            zIndex: 10 - Math.abs(Math.round(i - mid)),
          }}
        />
      ))}
    </div>
  )
}

function Thumb({ url }: { url: string | null }) {
  return url ? <img {...fadeInImage} className="rewind-thumb" src={smallCoverUrl(url)} alt="" loading="lazy" decoding="async" /> : <span className="rewind-thumb" />
}

/** Every distinct cover in the period, most-read first, for the opening wall. */
function coversOf(stats: ActivityStats): string[] {
  const all = [
    ...stats.topRead,
    ...stats.topByTime,
    ...stats.finished,
    ...stats.added,
    ...stats.dropped,
  ].map((s) => s.coverUrl)
  return [...new Set(all.filter((u): u is string => !!u))]
}

export interface RewindSlide {
  key: string
  node: ReactNode
  /**
   * The slide as one plain sentence for the live region, built from the figures rather than read off
   * the DOM: a count-up still shows 0 when the slide mounts, and block text joins without spaces.
   */
  spoken: string
  /** A cover blurred full-bleed behind the slide. Slides without one keep the plain brand dark. */
  backdrop?: string | null
  /**
   * Covers tiled into the sign-in page's tilted wall behind the slide, with the text set low on the
   * left like its wordmark. Too few covers draw the sign-in page's accent shapes instead.
   */
  mosaic?: string[]
}

/** A count with its noun, as the summary grid and the big figures say it. */
function countPhrase(id: string, value: number): string {
  switch (id) {
    case 'chapters-read':
      return plural(value, { one: '# chapter read', other: '# chapters read' })
    case 'volumes-read':
      return plural(value, { one: '# volume read', other: '# volumes read' })
    case 'downloaded':
      return plural(value, { one: '# chapter downloaded', other: '# chapters downloaded' })
    case 'series-added':
      return plural(value, { one: '# series added', other: '# series added' })
    case 'finished':
      return plural(value, { one: '# series finished', other: '# series finished' })
    case 'dropped':
      return plural(value, { one: '# series dropped', other: '# series dropped' })
    default:
      return formatNumber(value)
  }
}

function listOf(parts: string[]): string {
  return typeof Intl.ListFormat === 'function'
    ? new Intl.ListFormat(i18n.locale || undefined).format(parts)
    : parts.join(', ')
}

/** Phrases as sentences: each ends in a stop, so a screen reader pauses between them. */
function sentences(parts: (string | null | false | undefined)[]): string {
  return parts
    .filter((p): p is string => !!p && p.trim() !== '')
    .map((p) => (/[.!?。！？…]$/.test(p.trim()) ? p.trim() : `${p.trim()}.`))
    .join(' ')
}

/** Builds the intro slide deck; slides with nothing to show are skipped. */
export function buildSlides(stats: ActivityStats, label: string): RewindSlide[] {
  const slides: RewindSlide[] = []
  const t = stats.totals

  const covers = coversOf(stats)
  slides.push({
    key: 'title',
    mosaic: covers.length >= 4 ? covers : [],
    spoken: sentences([now`Your ${label}`]),
    node: (
      <div className="auth-content">
        <div className="auth-identity">
          <Reveal>
            <span className="brand-mark auth-brand-mark">
              <IconBrandMark />
            </span>
          </Reveal>
          <Reveal delay={0.25}>
            <h2 className="auth-wordmark">
              <Trans>Your {label}</Trans>
            </h2>
          </Reveal>
        </div>
      </div>
    ),
  })

  if (t.chaptersRead > 0 || t.volumesRead > 0) {
    const readValue = t.chaptersRead > 0 ? t.chaptersRead : t.volumesRead
    const volumesRead = t.volumesRead
    slides.push({
      key: 'read',
      spoken: sentences([
        countPhrase(t.chaptersRead > 0 ? 'chapters-read' : 'volumes-read', readValue),
        t.chaptersRead > 0 &&
          t.volumesRead > 0 &&
          plural(volumesRead, { one: '…plus # whole volume.', other: '…plus # whole volumes.' }),
      ]),
      node: (
        <Stack align="center" gap="xs">
          <Reveal>
            <BigNumber
              value={readValue}
              suffix={
                t.chaptersRead > 0 ? (
                  <Plural value={readValue} one="chapter read" other="chapters read" />
                ) : (
                  <Plural value={readValue} one="volume read" other="volumes read" />
                )
              }
            />
          </Reveal>
          {t.chaptersRead > 0 && t.volumesRead > 0 && (
            <Reveal delay={1.1}>
              <Text className="rewind-sub">
                <Plural value={volumesRead} one="…plus # whole volume." other="…plus # whole volumes." />
              </Text>
            </Reveal>
          )}
        </Stack>
      ),
    })
  }

  if (t.readingSeconds > 0) {
    const topByTime = stats.topByTime[0]
    const topByTimeSpent = topByTime ? formatTimeSpent(topByTime.seconds) : ''
    const topByTimeTitle = topByTime ? topByTime.title : ''
    const readingTime = formatTimeSpent(t.readingSeconds)
    slides.push({
      key: 'time',
      spoken: sentences([
        now`${readingTime} spent in the reader`,
        topByTime && now`${topByTimeSpent} of it on ${topByTimeTitle}.`,
      ]),
      backdrop: topByTime?.coverUrl,
      node: (
        <Stack align="center" gap="xs">
          <Poster url={topByTime?.coverUrl ?? null} />
          <Reveal>
            <Text className="rewind-title">{formatTimeSpent(t.readingSeconds)}</Text>
            <Text className="rewind-caption">
              <Trans comment="Caption under a value shown large above it on a Rewind slide; it finishes the sentence the value starts">spent in the reader</Trans>
            </Text>
          </Reveal>
          {stats.topByTime.length > 0 && (
            <Reveal delay={0.7}>
              <Text className="rewind-sub">
                <Trans>
                  {topByTimeSpent} of it on {topByTimeTitle}.
                </Trans>
              </Text>
            </Reveal>
          )}
        </Stack>
      ),
    })
  }

  const busiest = [...stats.timeline].sort((a, b) => b.chaptersRead - a.chaptersRead)[0]
  if (busiest && busiest.chaptersRead > 0 && busiest.bucket.length === 7) {
    const busiestMonth = monthName(Number(busiest.bucket.split('-')[1]))
    const busiestChapters = busiest.chaptersRead
    slides.push({
      key: 'busiest',
      spoken: sentences([
        now`${busiestMonth} was your busiest month`,
        plural(busiestChapters, { one: '# chapter in one month.', other: '# chapters in one month.' }),
      ]),
      node: (
        <Stack align="center" gap="xs">
          <Reveal>
            <Text className="rewind-title">{busiestMonth}</Text>
            <Text className="rewind-caption">
              <Trans comment="Caption under a value shown large above it on a Rewind slide; it finishes the sentence the value starts">was your busiest month</Trans>
            </Text>
          </Reveal>
          <Reveal delay={0.6}>
            <Text className="rewind-sub">
              <Plural
                value={busiestChapters}
                one="# chapter in one month."
                other="# chapters in one month."
              />
            </Text>
          </Reveal>
        </Stack>
      ),
    })
  }

  if (stats.topRead.length > 0) {
    const topReadTitle = stats.topRead[0].title
    const topReadCount = stats.topRead[0].count
    const runnersUp = listOf(stats.topRead.slice(1, 5).map((s) => s.title))
    slides.push({
      key: 'top-read',
      spoken: sentences([
        now`${topReadTitle} was your most read series`,
        plural(topReadCount, { one: '# chapter', other: '# chapters' }),
        stats.topRead.length > 1 &&
          now({
            message: `Then ${runnersUp}`,
            comment: 'Read out on a Rewind slide after the most read series: the next most read titles, as a list',
          }),
      ]),
      backdrop: stats.topRead[0].coverUrl,
      node: (
        <Stack align="center" gap="sm">
          <Poster url={stats.topRead[0].coverUrl} />
          <Reveal delay={0.2}>
            <Text className="rewind-title">{topReadTitle}</Text>
            <Text className="rewind-caption">
              <Trans comment="Caption under a value shown large above it on a Rewind slide; it finishes the sentence the value starts">was your most read series</Trans>
            </Text>
          </Reveal>
          <Reveal delay={0.6}>
            <Text className="rewind-sub">
              <Plural value={topReadCount} one="# chapter" other="# chapters" />
            </Text>
          </Reveal>
          {stats.topRead.length > 1 && (
            <Reveal delay={0.95}>
              <Stack gap={6} mt="md" align="flex-start" className="rewind-list">
                {stats.topRead.slice(1, 5).map((s, i) => (
                  <Text key={s.seriesId ?? s.title} className="rewind-list-line">
                    <span className="rewind-rank tnum">{i + 2}</span>
                    <Thumb url={s.coverUrl} />
                    <span className="rewind-list-title">{s.title}</span>
                  </Text>
                ))}
              </Stack>
            </Reveal>
          )}
        </Stack>
      ),
    })
  }

  if (stats.topGenres.length > 0) {
    const topGenreName = stats.topGenres[0].name
    const genreText = (name: string) => {
      const label = GENRE_LABELS[name]
      return label ? i18n._(label) : name
    }
    const topGenre = genreText(topGenreName)
    const alsoRead = listOf([
      ...stats.topGenres.slice(1, 6).map((g) => genreText(g.name)),
      ...stats.topTags.slice(0, 4).map((tag) => tag.name),
    ])
    slides.push({
      key: 'genres',
      spoken: sentences([
        now`${topGenre} was what you kept coming back to`,
        (stats.topGenres.length > 1 || stats.topTags.length > 0) &&
          now({
            message: `Also ${alsoRead}`,
            comment: 'Read out on a Rewind slide after the top genre: the other genres and tags read most, as a list',
          }),
      ]),
      node: (
        <Stack align="center" gap="sm">
          <Reveal>
            <Text className="rewind-title">
              <GenreLabel name={topGenreName} />
            </Text>
            <Text className="rewind-caption">
              <Trans comment="Caption under a value shown large above it on a Rewind slide; it finishes the sentence the value starts">was what you kept coming back to</Trans>
            </Text>
          </Reveal>
          {(stats.topGenres.length > 1 || stats.topTags.length > 0) && (
            <Reveal delay={0.7}>
              <TagChips className="rewind-chip-row">
                {stats.topGenres.slice(1, 6).map((g) => (
                  <TagChip key={g.name} dot="var(--brand)">
                    <GenreLabel name={g.name} />
                  </TagChip>
                ))}
                {stats.topTags.slice(0, 4).map((tag) => (
                  <TagChip key={tag.name}>{tag.name}</TagChip>
                ))}
              </TagChips>
            </Reveal>
          )}
        </Stack>
      ),
    })
  }

  if (t.seriesAdded > 0 || t.chaptersDownloaded > 0) {
    const seriesAdded = t.seriesAdded
    const chaptersDownloaded = t.chaptersDownloaded
    slides.push({
      key: 'growth',
      spoken: sentences([
        seriesAdded > 0 && countPhrase('series-added', seriesAdded),
        chaptersDownloaded > 0 && countPhrase('downloaded', chaptersDownloaded),
      ]),
      node: (
        <Stack align="center" gap="lg">
          <Group justify="center" className="rewind-figure-pair">
            {seriesAdded > 0 && (
              <Reveal>
                <BigNumber
                  value={seriesAdded}
                  suffix={<Plural value={seriesAdded} one="series added" other="series added" />}
                />
              </Reveal>
            )}
            {chaptersDownloaded > 0 && (
              <Reveal delay={0.55}>
                <BigNumber
                  value={chaptersDownloaded}
                  suffix={
                    <Plural
                      value={chaptersDownloaded}
                      one="chapter downloaded"
                      other="chapters downloaded"
                    />
                  }
                />
              </Reveal>
            )}
          </Group>
        </Stack>
      ),
    })
  }

  if (stats.finished.length > 0) {
    const finishedCount = stats.finished.length
    const onlyFinished = finishedCount === 1 ? stats.finished[0] : null
    const finishedTitle = onlyFinished?.title ?? ''
    const finishedList = listOf(stats.finished.slice(0, 5).map((s) => s.title))
    slides.push({
      key: 'finished',
      spoken: onlyFinished
        ? sentences([now`${finishedTitle}, seen through to the end`])
        : sentences([countPhrase('finished', finishedCount), finishedList]),
      backdrop: onlyFinished?.coverUrl,
      node: (
        <Stack align="center" gap="sm">
          {onlyFinished ? (
            <Poster url={onlyFinished.coverUrl} />
          ) : (
            <Reveal>
              <CoverFan urls={stats.finished.map((s) => s.coverUrl)} />
            </Reveal>
          )}
          <Reveal delay={0.2}>
            <Text className="rewind-title">
              {finishedCount === 1 ? (
                stats.finished[0].title
              ) : (
                <Plural value={finishedCount} one="# series finished" other="# series finished" />
              )}
            </Text>
            {finishedCount === 1 && (
              <Text className="rewind-caption">
                <Trans comment="Caption under a value shown large above it on a Rewind slide; it finishes the sentence the value starts">seen through to the end</Trans>
              </Text>
            )}
          </Reveal>
          {stats.finished.length > 1 && (
            <Reveal delay={0.65}>
              <Stack gap={4} align="center">
                {stats.finished.slice(0, 5).map((s, i) => (
                  <Text key={`${s.seriesId ?? s.title}-${i}`} className="rewind-list-line">
                    {s.title}
                  </Text>
                ))}
              </Stack>
            </Reveal>
          )}
        </Stack>
      ),
    })
  }

  if (stats.dropped.length > 0) {
    const droppedCount = stats.dropped.length
    const droppedList = listOf(
      stats.dropped.slice(0, 4).map(({ title, maxChapter }) =>
        maxChapter > 0 ? `${title}, ${now`dropped at ch. ${maxChapter}`}` : title,
      ),
    )
    slides.push({
      key: 'dropped',
      spoken: sentences([countPhrase('dropped', droppedCount), droppedList]),
      node: (
        <Stack align="center" gap="sm">
          <Reveal>
            <CoverFan urls={stats.dropped.map((s) => s.coverUrl)} muted />
          </Reveal>
          <Reveal delay={0.2}>
            <Text className="rewind-title">
              <Plural value={droppedCount} one="# series dropped" other="# series dropped" />
            </Text>
          </Reveal>
          <Reveal delay={0.65}>
            <Stack gap={4} align="center">
              {stats.dropped.slice(0, 4).map((s) => {
                const { title, maxChapter } = s
                return (
                  <Text key={s.seriesId ?? title} className="rewind-list-line">
                    {title}
                    {maxChapter > 0 && (
                      <span className="rewind-dim">
                        , <Trans>dropped at ch. {maxChapter}</Trans>
                      </span>
                    )}
                  </Text>
                )
              })}
            </Stack>
          </Reveal>
        </Stack>
      ),
    })
  }

  const summary = (
    [
      // `shown` overrides the plain number for figures that are not counts. `id` is the
      // stable key: `label` below renders as translated markup and must never be one.
      { id: 'chapters-read', value: t.chaptersRead },
      { id: 'volumes-read', value: t.volumesRead },
      {
        id: 'in-the-reader',
        value: t.readingSeconds,
        shown: formatTimeSpent(t.readingSeconds),
      },
      { id: 'downloaded', value: t.chaptersDownloaded },
      { id: 'series-added', value: t.seriesAdded },
      { id: 'finished', value: t.seriesFinished },
      { id: 'dropped', value: t.seriesDropped },
    ] as const
  ).filter((entry) => entry.value > 0)

  // A year whose only activity was removing series has no figure to show, so it ends on the title.
  if (summary.length > 0) {
    slides.push({
      key: 'summary',
      spoken: sentences(
        summary.map((entry) => {
          if ('shown' in entry) {
            const { shown } = entry
            return now`${shown} in the reader`
          }
          return countPhrase(entry.id, entry.value)
        }),
      ),
      node: (
        <Stack align="center" gap="lg">
          <Reveal>
            <SimpleGrid cols={{ base: 2, sm: 3 }} spacing="xl" className="rewind-summary-grid">
              {summary.map((entry) => (
                <div key={entry.id}>
                  <Text className="rewind-summary-number tnum">
                    {'shown' in entry ? entry.shown : formatNumber(entry.value)}
                  </Text>
                  <Text className="rewind-summary-label">
                    <SummaryLabel id={entry.id} value={entry.value} />
                  </Text>
                </div>
              ))}
            </SimpleGrid>
          </Reveal>
        </Stack>
      ),
    })
  }

  return slides
}

/** The summary grid's per-entry noun, pluralised by that row's own count. */
function SummaryLabel({ id, value }: { id: string; value: number }) {
  switch (id) {
    case 'chapters-read':
      return <Plural value={value} one="chapter read" other="chapters read" />
    case 'volumes-read':
      return <Plural value={value} one="volume read" other="volumes read" />
    case 'in-the-reader':
      return <Trans>in the reader</Trans>
    case 'downloaded':
      return <Plural value={value} one="chapter downloaded" other="chapters downloaded" />
    case 'series-added':
      return <Plural value={value} one="series added" other="series added" />
    case 'finished':
      return <Plural value={value} one="series finished" other="series finished" />
    case 'dropped':
      return <Plural value={value} one="series dropped" other="series dropped" />
    default:
      return null
  }
}
