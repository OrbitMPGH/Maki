import { memo } from 'react'
import { Skeleton, Text } from '@mantine/core'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { thumbHashStyle } from '../../lib/thumbhash'
import { fadeInImage } from '../../lib/useImageReveal'
import type { DiscoverRail } from '../../api/hooks'

/** Covers fanned behind each genre name. Three reads as a shelf; more is a smear at this size. */
const PEEK = 3

/** The wall while its rails load: tiles of the loaded size, so the page does not jump. */
export function DiscoverGenreWallSkeleton() {
  return (
    <div className="discover-genre-wall" aria-hidden>
      {Array.from({ length: 8 }, (_, i) => (
        <Skeleton key={i} h={80} radius="lg" />
      ))}
    </div>
  )
}

/**
 * Every genre as a tile, each showing the three most popular titles in it.
 *
 * <p>
 * This is what makes removing the Genres tab lossless: the tab was nineteen rails of forty, which
 * is a lot of page for a thing people use as a jumping-off point. The wall says the same nineteen
 * words, shows what is behind each, and opens the full rail on click.
 * </p>
 */
export const DiscoverGenreWall = memo(function DiscoverGenreWall({
  rails,
  onOpen,
}: {
  rails: DiscoverRail[] | undefined
  onOpen: (rail: DiscoverRail) => void
}) {
  if (!rails) return <DiscoverGenreWallSkeleton />
  if (rails.length === 0) return null

  return (
    <div className="discover-genre-wall">
      {rails.map((rail) => (
        <button
          key={rail.key}
          type="button"
          className="discover-genre-tile"
          onClick={() => onOpen(rail)}
        >
          <span className="discover-genre-stack" aria-hidden>
            {rail.items.slice(0, PEEK).map((item, n) => (
              <span
                key={item.providerId}
                className="discover-genre-peek"
                style={{ ...(item.thumbUrl ? thumbHashStyle(item.thumbHash) : null), '--n': n } as React.CSSProperties}
              >
                {item.thumbUrl && (
                  <img {...fadeInImage} src={smallCoverUrl(item.thumbUrl)} alt="" loading="lazy" decoding="async" />
                )}
              </span>
            ))}
          </span>
          <span className="discover-genre-text">
            <Text className="discover-genre-name">{rail.genre ?? rail.title}</Text>
            <Text className="discover-genre-top">{rail.items[0]?.title ?? ''}</Text>
          </span>
        </button>
      ))}
    </div>
  )
})
