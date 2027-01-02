/**
 * The four layers behind a hero band: the series' own poster filled to the band and lightly
 * blurred, a corner falloff, and two scrims over it rather than one flat wash. The recipe lives in
 * theme.css under `.series-hero-art` and friends; the reason a flat wash reads as a smudge is in
 * the comments there.
 *
 * Extracted so the series page and the Discover detail modal render the same band from one set of
 * elements. Two copies of a four-layer stack drift the first time one of the gradients is tuned.
 *
 * Swapping `coverUrl` cross-fades the incoming art over the outgoing layer once decoded rather than
 * flash-swapping a single div's `backgroundImage`.
 */
import { useEffect, useState } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { CINEMATIC, DUR, pacedMs } from '../../lib/motion'

interface BackdropLayerState {
  shown: string | null
  prev: string | null
  entering: boolean
}

export function HeroBackdrop({
  coverUrl,
  cinematic = false,
  fullCover = false,
}: {
  coverUrl: string | null | undefined
  /** Uses the slower `CINEMATIC.backdrop` cross-fade (Discover hero pick swaps). */
  cinematic?: boolean
  /** Draws from the 400 px poster instead of the 240 px one, for art stretched across a wide card. */
  fullCover?: boolean
}) {
  const backdrop = (fullCover ? coverUrl : smallCoverUrl(coverUrl)) ?? null
  // Art the browser already holds shows at once; anything else waits for its load and fades in, as
  // a later swap does, rather than painting the band in strips as it arrives.
  const [layer, setLayer] = useState<BackdropLayerState>(() => ({
    shown: backdrop && (reduceMotion() || isLoaded(backdrop)) ? backdrop : null,
    prev: null,
    entering: false,
  }))

  useEffect(() => {
    if (backdrop === layer.shown) return
    if (!backdrop || reduceMotion()) {
      setLayer({ shown: backdrop, prev: null, entering: false })
      return
    }
    let cancelled = false
    const commit = () => {
      if (cancelled) return
      setLayer((cur) =>
        cur.shown === backdrop ? cur : { shown: backdrop, prev: cur.shown, entering: true },
      )
    }
    const img = new Image()
    img.src = backdrop
    if (img.complete) {
      commit()
    } else {
      img.onload = commit
      img.onerror = commit
    }
    return () => {
      cancelled = true
      img.onload = null
      img.onerror = null
    }
  }, [backdrop, layer.shown])

  const fadeMs = pacedMs(cinematic ? CINEMATIC.backdrop : DUR.slow)

  useEffect(() => {
    if (!layer.entering) return
    const timer = window.setTimeout(() => {
      setLayer((cur) => (cur.entering ? { shown: cur.shown, prev: null, entering: false } : cur))
    }, fadeMs + 60)
    return () => window.clearTimeout(timer)
  }, [layer.entering, layer.prev, layer.shown, fadeMs])

  // Until the first art is there the band has the cover's blur, which this heavy a wash hardly tells apart.
  const waiting = layer.prev === null && (layer.shown === null || layer.entering) ? coverWaitStyle(coverUrl) : undefined

  return (
    <>
      {waiting && <div className="series-hero-art" style={waiting} aria-hidden />}
      {layer.prev && (
        <div
          className="series-hero-art"
          style={{ backgroundImage: `url(${layer.prev})` }}
          aria-hidden
        />
      )}
      {layer.shown && (
        <div
          key={layer.shown}
          className={layer.entering ? 'series-hero-art series-hero-art-entering' : 'series-hero-art'}
          style={{
            backgroundImage: `url(${layer.shown})`,
            animationDuration: layer.entering ? `${fadeMs}ms` : undefined,
          }}
          aria-hidden
        />
      )}
      <div className="series-hero-falloff" aria-hidden />
      <div className="series-hero-scrim-x" aria-hidden />
      <div className="series-hero-scrim-y" aria-hidden />
    </>
  )
}

function isLoaded(url: string): boolean {
  const img = new Image()
  img.src = url
  return img.complete
}
