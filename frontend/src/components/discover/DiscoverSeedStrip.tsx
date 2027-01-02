import { useMemo } from 'react'
import { Link } from 'react-router-dom'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { Trans, useLingui } from '@lingui/react/macro'
import { useSeriesLookup } from '../../api/seriesLookup'
import { useSeries, type RecommendationItem } from '../../api/hooks'
import { formatNumber } from '../../format'
import { IconX } from '../../lib/icons'
import { fadeInImage } from '../../lib/useImageReveal'

export interface Seed {
  mangaBakaId: number
  /** Null for a series that has left the library: it is known from the titles picked for it. */
  seriesId: number | null
  title: string
  coverUrl: string | null
  readChapterCount: number | null
  chapterFileCount: number
}

/** The name and cover a pick carries of the series it was picked for. */
function seedFromPicks(id: number, picks: readonly RecommendationItem[]): Seed | null {
  const key = String(id)
  for (const p of picks) {
    const [title, coverUrl] =
      p.becauseOfId === key
        ? [p.becauseOfTitle, p.becauseOfThumbUrl]
        : p.relatedToId === key
          ? [p.relatedToTitle, p.relatedToThumbUrl]
          : p.coReadWithId === key
            ? [p.coReadWithTitle, p.coReadWithThumbUrl]
            : []
    if (title) return { mangaBakaId: id, seriesId: null, title, coverUrl: coverUrl ?? null, readChapterCount: null, chapterFileCount: 0 }
  }
  return null
}

const NONE: readonly RecommendationItem[] = []

/**
 * The series behind a personalised rail's MangaBaka ids, resolved against the library list every page
 * already holds. One that left the library takes its name from `picks`; without those it is dropped.
 * Undefined until that list is there.
 */
export function useSeeds(seedIds: readonly number[], picks = NONE): Seed[] | undefined {
  const { data: lookup, isError } = useSeriesLookup()
  // The full list only when another page already loaded it; disabled, it subscribes without fetching.
  const { data: cachedLibrary } = useSeries(false)
  return useMemo(() => {
    if (!lookup && !isError) return undefined
    const cachedById = cachedLibrary ? new Map(cachedLibrary.map((s) => [s.id, s])) : null
    const byMangaBaka = new Map(
      (lookup ?? [])
        .filter((s) => !s.archived && s.mangaBakaId != null)
        .map((s): [number, Seed] => {
          const full = cachedById?.get(s.id)
          return [
            s.mangaBakaId as number,
            {
              mangaBakaId: s.mangaBakaId as number,
              seriesId: s.id,
              coverUrl: s.coverUrl,
              title: s.displayTitle ?? full?.displayTitle ?? '',
              readChapterCount: full?.readChapterCount ?? null,
              chapterFileCount: full?.chapterFileCount ?? 0,
            },
          ]
        }),
    )
    return seedIds.map((id) => byMangaBaka.get(id) ?? seedFromPicks(id, picks)).filter((s) => s != null)
  }, [lookup, isError, cachedLibrary, seedIds, picks])
}

/**
 * The library series a personalised rail was built from, as the covers themselves.
 *
 * <p>
 * The rail's own subtitle names them in prose ("Because you read A, B and C and 3 more"), which is
 * a list of strings about series the reader owns and could recognise on sight. This shows the
 * covers instead, and each one is a link back into the library.
 * </p>
 *
 * <p>
 * The rail carries MangaBaka ids, not series: the seeds come from the recommender, which has no
 * library rows in scope. `useSeeds` resolves them.
 * </p>
 */
export function DiscoverSeedStrip({
  seedIds,
  label,
  selected,
  onSelect,
  all,
  picks,
}: {
  seedIds: number[]
  label?: string
  /** With `onSelect`, the seed whose picks the rail is narrowed to; null shows them all. */
  selected?: number | null
  /** Makes each seed a toggle that narrows the rail to it, instead of a link to the series. */
  onSelect?: (seedId: number | null) => void
  /** With `onSelect`, puts a button for every seed together in front. */
  all?: boolean
  /** The rail's titles, which name a seed that has left the library. */
  picks?: readonly RecommendationItem[]
}) {
  const { t } = useLingui()
  const resolvedLabel = label ?? t`Because you read`
  const seeds = useSeeds(seedIds, picks)

  if (!seeds?.length) return null

  return (
    <div className="discover-seeds">
      <span className="discover-seeds-label">{resolvedLabel}</span>
      <div className="discover-seeds-row" data-many={seeds.length > 6 || undefined}>
        {onSelect && all && (
          <button
            type="button"
            className="discover-seed discover-seed-all"
            data-selectable
            aria-pressed={selected == null}
            onClick={() => onSelect(null)}
          >
            {t`All`}
          </button>
        )}
        {seeds.map((s) => {
          const body = (
            <>
              {s.coverUrl ? (
                <img {...fadeInImage} src={smallCoverUrl(s.coverUrl)} alt="" loading="lazy" decoding="async" />
              ) : (
                <span className="discover-seed-blank" aria-hidden />
              )}
              <span className="discover-seed-body">
                <span className="discover-seed-title">{s.title}</span>
                <span className="discover-seed-meta">{progressOf(s)}</span>
              </span>
            </>
          )
          if (!onSelect) {
            return (
              <Link key={s.mangaBakaId} to={`/series/${s.seriesId}`} className="discover-seed" data-tip={s.title}>
                {body}
              </Link>
            )
          }
          const on = selected === s.mangaBakaId
          return (
            <button
              key={s.mangaBakaId}
              type="button"
              className="discover-seed"
              data-selectable
              aria-pressed={on}
              data-tip={on ? t`Show picks from every series` : t`Only picks from ${s.title}`}
              onClick={() => onSelect(on ? null : s.mangaBakaId)}
            >
              {body}
              {on && (
                <span className="discover-seed-clear" aria-hidden>
                  <IconX size={11} />
                </span>
              )}
            </button>
          )
        })}
      </div>
    </div>
  )
}

/**
 * How far through the seed the reader is, against what is on disk rather than the provider's
 * chapter count: the denominator has to be something the reader can actually reach.
 *
 * `readChapterCount` is null on a series that was never tracked, which must not render as zero
 * read — those seeds show nothing rather than a wrong number.
 */
function progressOf(s: { readChapterCount: number | null; chapterFileCount: number }) {
  if (s.readChapterCount == null) return null
  if (s.chapterFileCount > 0 && s.readChapterCount >= s.chapterFileCount) return <Trans>Caught up</Trans>
  const read = formatNumber(s.readChapterCount)
  const total = formatNumber(s.chapterFileCount)
  return (
    <Trans>
      Ch. {read} of {total}
    </Trans>
  )
}
