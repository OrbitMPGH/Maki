import { useCallback, useEffect, useRef, useState, type CSSProperties, type ReactNode } from 'react'
import { Text, Title } from '@mantine/core'
import { getInitialize } from '../../api/client'
import { IconBrandMark, type BrandMood } from '../IconBrandMark'
import { Callout } from '../ui/Callout'

const SHAPES = Array.from({ length: 50 }, (_, i) => 10 + ((i * 37) % 62))
type ArtMode = 'pending' | 'shapes' | 'covers'
const ART_KEY = 'auth-art'
const ART_PENDING_MS = 1500
const ART_COVERS_MS = 5000

function readArt(): ArtMode {
  try {
    const v = localStorage.getItem(ART_KEY)
    if (v === 'shapes' || v === 'covers') return v
  } catch { /* private mode */ }
  return 'pending'
}

function writeArt(mode: 'shapes' | 'covers') {
  try { localStorage.setItem(ART_KEY, mode) } catch { /* private mode */ }
}

function useAuthArt() {
  const [mode, setMode] = useState<ArtMode>(readArt)
  const [mosaicUrl, setMosaicUrl] = useState<string | null>(null)
  const modeRef = useRef(mode)
  const coversLoaded = useRef(false)

  const commit = useCallback((next: ArtMode) => {
    modeRef.current = next
    setMode(next)
  }, [])

  useEffect(() => {
    let live = true
    let coversExpected = false
    const fallBack = () => { if (modeRef.current !== 'shapes') commit('shapes') }
    getInitialize()
      .then((init) => {
        if (!live) return
        if (init.signInCovers) {
          coversExpected = true
          setMosaicUrl(`${init.apiRoot}/signin/mosaic.webp`)
        } else {
          commit('shapes')
          writeArt('shapes')
        }
      })
      .catch(() => { if (live) commit('shapes') })
    const timers = [
      window.setTimeout(() => { if (!coversExpected && modeRef.current === 'pending') fallBack() }, ART_PENDING_MS),
      window.setTimeout(() => { if (!coversLoaded.current) fallBack() }, ART_COVERS_MS),
    ]
    return () => {
      live = false
      timers.forEach((id) => window.clearTimeout(id))
    }
  }, [commit])

  return {
    mode,
    mosaicUrl,
    onCoversLoad: () => {
      coversLoaded.current = true
      writeArt('covers')
      if (modeRef.current !== 'shapes') commit('covers')
    },
    onCoversError: () => {
      commit('shapes')
      if (!mosaicUrl) return
      fetch(mosaicUrl)
        .then((res) => {
          void res.body?.cancel()
          if (res.status >= 400 && res.status < 500) writeArt('shapes')
        })
        .catch(() => {})
    },
  }
}

export function AuthBandShapes() {
  return (
    <div className="auth-band-shapes">
      {SHAPES.map((shade, i) => <span key={i} style={{ '--shade': `${shade}%` } as CSSProperties} />)}
    </div>
  )
}

export function AuthFrame({
  title,
  subtitle,
  children,
  footer,
  cardFooter,
  mood = 'awake',
}: {
  title: string
  subtitle?: ReactNode
  children: ReactNode
  footer?: ReactNode
  cardFooter?: ReactNode
  mood?: BrandMood
}) {
  const { mode, mosaicUrl, onCoversLoad, onCoversError } = useAuthArt()
  return (
    <div className="auth-frame" data-art={mode}>
      <div className="auth-band" aria-hidden>
        <AuthBandShapes />
        {mosaicUrl && (
          <img
            className="auth-band-covers"
            data-no-cover-fallback
            src={mosaicUrl}
            alt=""
            decoding="async"
            onLoad={onCoversLoad}
            onError={onCoversError}
          />
        )}
        <div className="auth-band-scrim" />
      </div>
      <div className="auth-content">
        <div className="auth-identity">
          <MoodMark mood={mood} />
          <h1 className="auth-wordmark">Maki</h1>
        </div>
        <div className="auth-column">
          <div className="auth-panel auth-card">
            <header className="auth-card-head">
              <Title order={2} className="auth-panel-title">{title}</Title>
              {subtitle && <Text className="auth-card-description">{subtitle}</Text>}
            </header>
            <div className="auth-card-body">{children}</div>
            {cardFooter && <div className="auth-card-foot">{cardFooter}</div>}
          </div>
          {footer}
        </div>
      </div>
    </div>
  )
}

function MoodMark({ mood }: { mood: BrandMood }) {
  const [faces, setFaces] = useState([{ mood, key: 0 }])
  const current = faces[faces.length - 1]
  if (current.mood !== mood) setFaces([current, { mood, key: current.key + 1 }])
  return (
    <span className="brand-mark auth-brand-mark">
      {faces.map((face) => (
        <span
          key={face.key}
          className="brand-mood"
          data-leaving={face !== current || undefined}
          onAnimationEnd={face !== current ? () => setFaces((all) => all.filter((f) => f.key !== face.key)) : undefined}
        >
          <IconBrandMark mood={face.mood} />
        </span>
      ))}
    </span>
  )
}

export function AuthError({ children }: { children: ReactNode }) {
  return <Callout tone="danger" role="alert">{children}</Callout>
}
