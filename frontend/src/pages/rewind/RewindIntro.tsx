import '../../styles/stats.css'
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { ActionIcon, VisuallyHidden } from '@mantine/core'
import { IconChevronLeft, IconChevronRight, IconPlayerPauseFilled, IconPlayerPlayFilled, IconX } from '../../lib/icons'
import { useReduceMotion } from '../../lib/a11yPrefs'
import { CINEMATIC, DUR, DWELL, EASE_CSS, EASE_LOOP_CSS, EASE_MOVE_CSS, pacedMs } from '../../lib/motion'
import { useLingui } from '@lingui/react/macro'
import type { ActivityStats } from '../../api/hooks'
import { buildSlides } from './slides'
import { AuthBandShapes } from '../../components/auth/AuthFrame'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { fadeInImage } from '../../lib/useImageReveal'
import { useModalHistory } from '../../lib/useModalHistory'

const SLIDE_MS = DWELL.rewindSlide * 1000

/**
 * Fullscreen story-style overlay (Spotify-Wrapped feel): segmented progress bar,
 * auto-advance, tap/arrow navigation, Esc, Back or the close button to leave. Rendered
 * through a portal so it sits above the AppShell. It fades out before `onClose` runs, and until then
 * it keeps the pointer and the keyboard, so nothing under it can be pressed.
 */
export function RewindIntro({
  stats,
  label,
  onClose,
}: {
  stats: ActivityStats
  label: string
  onClose: () => void
}) {
  const { t, i18n } = useLingui()
  const reduced = useReduceMotion()
  // `i18n.locale` is not read directly here, but `buildSlides` renders translated markup, so a
  // language switch would otherwise leave the deck frozen in whatever language built it.
  const slides = useMemo(() => buildSlides(stats, label), [stats, label, i18n.locale])
  const [index, setIndex] = useState(0)
  const [paused, setPaused] = useState(false)
  // Time already spent on the current slide, so a resume finishes the slide instead of restarting it.
  const elapsed = useRef(0)
  const overlayRef = useRef<HTMLDivElement>(null)
  const prevRef = useRef<HTMLButtonElement>(null)
  const nextRef = useRef<HTMLButtonElement>(null)
  const pauseRef = useRef<HTMLButtonElement>(null)
  const closeRef = useRef<HTMLButtonElement>(null)
  const isFirst = index === 0
  const isLast = index === slides.length - 1
  const [leaving, setLeaving] = useState(false)
  const leave = useCallback(() => setLeaving(true), [])
  useModalHistory(!leaving, leave)
  const latestClose = useRef(onClose)
  latestClose.current = onClose
  useLayoutEffect(() => {
    if (!leaving) return
    const el = overlayRef.current
    // From where it is: it can be closed before it has faded in.
    el?.animate([{ opacity: getComputedStyle(el).opacity }, { opacity: 0 }], {
      duration: pacedMs(DUR.slide),
      easing: EASE_MOVE_CSS,
      fill: 'forwards',
    })
    const id = window.setTimeout(() => latestClose.current(), pacedMs(DUR.slide))
    return () => window.clearTimeout(id)
  }, [leaving])
  // What a screen reader hears when the slide changes: its place in the deck, then its text.
  const [spoken, setSpoken] = useState('')

  const next = useCallback(() => {
    setIndex((i) => Math.min(i + 1, slides.length - 1))
  }, [slides.length])
  const prev = useCallback(() => setIndex((i) => Math.max(i - 1, 0)), [])

  // Auto-advance; the last slide stays until dismissed. Declared before the timer so a new slide
  // starts from zero after the old slide's cleanup has added its time.
  useEffect(() => {
    elapsed.current = 0
  }, [index])
  useEffect(() => {
    // Under reduced motion nothing moves on its own: the reader taps or presses through.
    if (isLast || paused || reduced || leaving) return
    const started = performance.now()
    const timer = setTimeout(next, Math.max(0, SLIDE_MS - elapsed.current))
    return () => {
      clearTimeout(timer)
      elapsed.current += performance.now() - started
    }
  }, [index, isLast, next, paused, reduced, leaving])

  // Focus moves into the overlay while it is open and goes back to the Play button afterwards.
  useEffect(() => {
    const opener = document.activeElement instanceof HTMLElement ? document.activeElement : null
    overlayRef.current?.focus()
    return () => opener?.focus()
  }, [])

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (leaving) {
        e.preventDefault()
        e.stopImmediatePropagation()
      } else if (e.key === 'Escape') {
        leave()
      } else if (e.key === 'Tab') {
        // Nothing behind the overlay is reachable: Tab cycles the overlay and its buttons.
        e.preventDefault()
        const stops = [overlayRef.current, prevRef.current, nextRef.current, pauseRef.current, closeRef.current].filter(
          (s) => s !== null,
        )
        const at = stops.indexOf(document.activeElement as HTMLDivElement | HTMLButtonElement)
        stops[(at + (e.shiftKey ? stops.length - 1 : 1)) % stops.length]?.focus()
      } else if (e.key === ' ' && e.target instanceof HTMLButtonElement) {
        // Space on the focused close button closes; it should not also advance the slide.
      } else if (e.key === 'ArrowRight' || e.key === ' ') {
        e.preventDefault()
        next()
      } else if (e.key === 'ArrowLeft') {
        e.preventDefault()
        prev()
      }
    }
    // While it leaves it takes the keys before anything on the page does.
    window.addEventListener('keydown', onKey, leaving)
    return () => window.removeEventListener('keydown', onKey, leaving)
  }, [leave, leaving, next, prev])

  // Lock page scroll while the overlay is up. In the installed iOS app the shell's <main> is the
  // scroller (lib/pageScroll.ts), so it is locked too.
  useEffect(() => {
    const previous = document.body.style.overflow
    document.body.style.overflow = 'hidden'
    const inner =
      document.documentElement.dataset.scroll === 'inner' ? document.getElementById('main') : null
    const previousInner = inner?.style.overflow ?? ''
    if (inner) inner.style.overflow = 'hidden'
    return () => {
      document.body.style.overflow = previous
      if (inner) inner.style.overflow = previousInner
    }
  }, [])

  const onTap = (e: React.MouseEvent<HTMLDivElement>) => {
    if (leaving) return
    const { left, width } = e.currentTarget.getBoundingClientRect()
    const inLeftThird = (e.clientX - left) / width < 1 / 3
    if (inLeftThird) prev()
    else if (isLast) leave()
    else next()
  }

  const slide = slides[index]
  const slideNumber = index + 1
  const slideCount = slides.length
  const slideText = slide.spoken
  useEffect(() => {
    setSpoken(`${t`Slide ${slideNumber} of ${slideCount}`}. ${slideText}`)
  }, [t, slideNumber, slideCount, slideText])

  // The last slide has no Pause button. If it had focus, focus would drop to the page behind the
  // dialog, so it moves to Close. Only on arriving there: on open, focus belongs to the opener.
  const wasLast = useRef(isLast)
  useLayoutEffect(() => {
    const arrived = isLast && !wasLast.current
    wasLast.current = isLast
    if (!arrived) return
    const active = document.activeElement
    if (!active || active === document.body || !overlayRef.current?.contains(active)) closeRef.current?.focus()
  }, [isLast])
  // Keyed by what is drawn rather than by slide, so two slides on the same cover hold it instead of
  // flashing it out and back in.
  const backdropKey = slide.mosaic ? 'mosaic' : (slide.backdrop ?? 'none')

  return createPortal(
    <div
      ref={overlayRef}
      className="rewind-overlay"
      role="dialog"
      aria-modal="true"
      aria-label={t`${label} Rewind`}
      tabIndex={-1}
      style={{ outline: 'none' }}
      onClick={onTap}
    >
      {backdropKey !== 'none' && (
        <RewindStage key={backdropKey} reduced={reduced} mosaic={slide.mosaic} backdrop={slide.backdrop} />
      )}

      <div className="rewind-progress" aria-hidden>
        {slides.map((s, i) => (
          <div key={s.key} className="rewind-progress-track">
            {i < index && <div className="rewind-progress-fill" style={{ width: '100%' }} />}
            {i === index &&
              (reduced || isLast ? (
                <div className="rewind-progress-fill" style={{ width: '100%' }} />
              ) : (
                <div
                  key={index}
                  className="rewind-progress-fill rewind-progress-timed"
                  style={{ animationDuration: `${SLIDE_MS}ms`, animationPlayState: paused || leaving ? 'paused' : 'running' }}
                />
              ))}
          </div>
        ))}
      </div>

      <VisuallyHidden aria-live="polite" aria-atomic>
        {spoken}
      </VisuallyHidden>

      {/* At either end the button stays focusable and does nothing, so focus is not dropped. */}
      <ActionIcon
        ref={prevRef}
        className="rewind-nav"
        data-side="prev"
        variant="subtle"
        color="var(--on-art-ink)"
        size="xl"
        aria-label={t`Previous slide`}
        aria-disabled={isFirst || undefined}
        data-disabled={isFirst || undefined}
        onClick={(e) => {
          e.stopPropagation()
          prev()
        }}
      >
        <IconChevronLeft size={26} />
      </ActionIcon>
      <ActionIcon
        ref={nextRef}
        className="rewind-nav"
        data-side="next"
        variant="subtle"
        color="var(--on-art-ink)"
        size="xl"
        aria-label={t`Next slide`}
        aria-disabled={isLast || undefined}
        data-disabled={isLast || undefined}
        onClick={(e) => {
          e.stopPropagation()
          next()
        }}
      >
        <IconChevronRight size={26} />
      </ActionIcon>

      <div className="rewind-controls">
        {!isLast && !reduced && (
          <ActionIcon
            ref={pauseRef}
            variant="subtle"
            color="var(--on-art-ink)"
            size="lg"
            aria-label={paused ? t`Resume Rewind` : t`Pause Rewind`}
            aria-pressed={paused}
            onClick={(e) => {
              e.stopPropagation()
              setPaused((p) => !p)
            }}
          >
            {paused ? <IconPlayerPlayFilled size={18} /> : <IconPlayerPauseFilled size={18} />}
          </ActionIcon>
        )}
        <ActionIcon
          ref={closeRef}
          variant="subtle"
          color="var(--on-art-ink)"
          size="lg"
          aria-label={t`Close Rewind`}
          onClick={(e) => {
            e.stopPropagation()
            leave()
          }}
        >
          <IconX size={22} />
        </ActionIcon>
      </div>

      <RewindSlideFrame key={slide.key} reduced={reduced} isWall={Boolean(slide.mosaic)}>
        {slide.node}
      </RewindSlideFrame>
    </div>,
    document.body,
  )
}

function RewindStage({
  reduced,
  mosaic,
  backdrop,
}: {
  reduced: boolean
  mosaic?: string[]
  backdrop?: string | null
}) {
  const stageRef = useRef<HTMLDivElement>(null)
  const wallRef = useRef<HTMLDivElement>(null)
  const backdropRef = useRef<HTMLDivElement>(null)

  useLayoutEffect(() => {
    if (reduced) return
    const anims: Animation[] = []
    const stage = stageRef.current
    if (stage && typeof stage.animate === 'function') {
      anims.push(
        stage.animate([{ opacity: 0 }, { opacity: 1 }], {
          duration: pacedMs(CINEMATIC.backdrop),
          easing: EASE_MOVE_CSS,
        }),
      )
    }
    const wall = wallRef.current
    if (wall && typeof wall.animate === 'function') {
      anims.push(
        wall.animate([{ transform: 'translateY(0)' }, { transform: 'translateY(-120px)' }], {
          duration: (DWELL.rewindSlide + 2) * 1000,
          easing: EASE_LOOP_CSS,
          fill: 'forwards',
        }),
      )
    }
    const bg = backdropRef.current
    if (bg && typeof bg.animate === 'function') {
      anims.push(
        bg.animate([{ transform: 'scale(1.12)' }, { transform: 'scale(1)' }], {
          duration: (DWELL.rewindSlide + 1) * 1000,
          easing: EASE_CSS,
          fill: 'forwards',
        }),
      )
    }
    return () => {
      for (const a of anims) a.cancel()
    }
  }, [reduced])

  return (
    <div ref={stageRef} className="rewind-stage" aria-hidden>
      {mosaic ? (
        <div className="auth-band">
          <div ref={wallRef} className="rewind-wall">
            {mosaic.length > 0 ? (
              <div className="auth-band-shapes rewind-wall-covers">
                {Array.from({ length: 60 }, (_, i) => (
                  <img {...fadeInImage} key={i} src={smallCoverUrl(mosaic[i % mosaic.length])} alt="" loading="lazy" decoding="async" />
                ))}
              </div>
            ) : (
              <AuthBandShapes />
            )}
          </div>
          <div className="auth-band-scrim" />
        </div>
      ) : (
        <>
          <div
            ref={backdropRef}
            className="rewind-backdrop"
            style={{ backgroundImage: `url("${smallCoverUrl(backdrop)}")` }}
          />
          <div className="rewind-scrim" />
        </>
      )}
    </div>
  )
}

function RewindSlideFrame({
  reduced,
  isWall,
  children,
}: {
  reduced: boolean
  isWall: boolean
  children: React.ReactNode
}) {
  const ref = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const el = ref.current
    if (reduced || !el || typeof el.animate !== 'function') return
    const anim = el.animate(
      [
        { opacity: 0, offset: 0, easing: EASE_MOVE_CSS },
        { transform: 'translateY(40px)', offset: 0, easing: EASE_CSS },
        { opacity: 1, transform: 'none' },
      ],
      { duration: pacedMs(CINEMATIC.enter) },
    )
    return () => anim.cancel()
  }, [reduced])

  return (
    <div ref={ref} className="rewind-slide" data-wall={isWall || undefined}>
      {children}
    </div>
  )
}
