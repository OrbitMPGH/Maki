import { useEffect, useState } from 'react'
import { reduceMotion } from '../../lib/a11yPrefs'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { CINEMATIC, DUR, pacedMs } from '../../lib/motion'

interface BackdropLayerState { shown: string | null; prev: string | null; entering: boolean }

export function HeroBackdrop({ coverUrl, cinematic = false, fullCover = false }:  { coverUrl: string | null | undefined; cinematic?: boolean; fullCover?: boolean }) {
  const backdrop = (fullCover ? coverUrl : smallCoverUrl(coverUrl)) ?? null
  const [layer, setLayer] = useState<BackdropLayerState>(() => ({ shown: backdrop && (reduceMotion() || isLoaded(backdrop)) ? backdrop : null, prev: null, entering: false }))
  useEffect(() => {
    if (backdrop === layer.shown) return
    if (!backdrop || reduceMotion()) { setLayer({ shown: backdrop, prev: null, entering: false }); return }
    let cancelled = false
    const commit = () => {
      if (cancelled) return
      setLayer((cur) => cur.shown === backdrop ? cur : { shown: backdrop, prev: cur.shown, entering: true })
    }
    const img = new Image()
    img.src = backdrop
    if (img.complete) { commit() } else { img.onload = commit; img.onerror = commit }
    return () => { cancelled = true; img.onload = null; img.onerror = null }
  }, [backdrop, layer.shown])
  const fadeMs = pacedMs(cinematic ? CINEMATIC.backdrop : DUR.slow)
  useEffect(() => {
    if (!layer.entering) return
    const timer = window.setTimeout(() => { setLayer((cur) => (cur.entering ? { shown: cur.shown, prev: null, entering: false } : cur)) }, fadeMs + 60)
    return () => window.clearTimeout(timer)
  }, [layer.entering, layer.prev, layer.shown, fadeMs])
  return (
    <>
      {layer.prev && (<div className="series-hero-art" style={{ backgroundImage: `url(${layer.prev})` }} aria-hidden />)}
      {layer.shown && (
        <div
          key={layer.shown} className={layer.entering ? 'series-hero-art series-hero-art-entering' : 'series-hero-art'}
          style={{ backgroundImage: `url(${layer.shown})`, animationDuration: layer.entering ? `${fadeMs}ms` : undefined }} aria-hidden
        />
      )}
      <div className="series-hero-falloff" aria-hidden />
      <div className="series-hero-scrim-x" aria-hidden />
      <div className="series-hero-scrim-y" aria-hidden />
    </>
  )
}

function isLoaded(url: string): boolean { const img = new Image(); img.src = url; return img.complete }
