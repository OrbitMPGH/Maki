import { Skeleton } from '@mantine/core'
import { useEffect, useState } from 'react'
import { fadeInImage } from '../../lib/useImageReveal'
import { coverWaitStyle } from '../../lib/thumbhash'

/** What the page that opened this one had on screen already: the cover's picture and the title. */
export interface HandedCover {
  src: string | null
  title: string
}

/**
 * The poster of the series hero, for the loaded page and for its skeleton. Its place and size come from
 * `.series-hero-poster` alone, so both stand on the same pixels at every width.
 *
 * `cover` is undefined while the series loads and null when it has none. `handed` is shown from the
 * first frame and until the real cover can be drawn, so the picture never goes away in between.
 */
export function HeroPoster({
  cover,
  title = '',
  handed,
}: {
  cover: string | null | undefined
  title?: string
  handed?: HandedCover | null
}) {
  const given = handed?.src ?? null
  const [ready, setReady] = useState<string | null>(null)
  const swapping = Boolean(cover && given && cover !== given)
  useEffect(() => {
    if (!swapping || !cover) return
    let gone = false
    const img = new Image()
    img.src = cover
    // A cover that can't be decoded goes in anyway, for the browser to show what it shows today.
    const done = () => {
      if (!gone) setReady(cover)
    }
    img.decode().then(done, done)
    return () => {
      gone = true
    }
  }, [swapping, cover])

  const src = swapping && ready !== cover ? given : (cover ?? (cover === undefined ? given : null))
  if (!src) {
    return cover === undefined ? (
      <div className="series-hero-poster" data-waiting aria-hidden>
        <Skeleton h="100%" radius="inherit" />
      </div>
    ) : null
  }
  const poster = (
    <img
      {...(given ? { decoding: 'sync' as const } : fadeInImage)}
      className="series-hero-poster"
      src={src}
      alt={title || handed?.title || ''}
      fetchPriority="high"
    />
  )
  // A picture that was handed over is there already; only one that has to load needs its blur behind it.
  return given ? (
    poster
  ) : (
    <span className="hero-poster-frame" data-own style={coverWaitStyle(src)}>
      {poster}
    </span>
  )
}
