import { Trans } from '@lingui/react/macro'
import { IconArrowDown, IconArrowUp, IconCheck, IconLoader2 } from '../../lib/icons'

const RING_RADIUS = 15.5
const RING_LENGTH = 2 * Math.PI * RING_RADIUS

export default function NextChapterHint({ progress, pulling, opening = false, leaving = false, atEnd, nextLabel, fallbackLabel }:  {
  progress: number; pulling: boolean; opening?: boolean; leaving?: boolean; atEnd: boolean; nextLabel?: string | null;
  fallbackLabel?: React.ReactNode;
}) {
  const ready = !atEnd && (opening || (pulling && progress >= 1))
  const state = atEnd ? 'end' : ready ? 'ready' : 'filling'
  let eyebrow: React.ReactNode = null
  let title: React.ReactNode
  if (atEnd) { title = <Trans>No more chapters</Trans> } else if (opening) {
    eyebrow = nextLabel ? <Trans context="next chapter gesture">Opening</Trans> : null
    title = nextLabel || <Trans>Opening next chapter</Trans>
  } else if (nextLabel) {
    eyebrow = !pulling ? (<Trans context="next chapter gesture">Scroll</Trans>) : ready ? (<Trans context="next chapter gesture">Release</Trans>) : (<Trans context="next chapter gesture">Pull up</Trans>)
    title = nextLabel
  } else {
    title = fallbackLabel ?? (!pulling ? (<Trans>Scroll for next chapter</Trans>) : ready ? (<Trans>Release for next chapter</Trans>) : (<Trans>Pull up for next chapter</Trans>))
  }
  const spinning = opening && !atEnd
  const Glyph = spinning ? IconLoader2 : ready || atEnd ? IconCheck : pulling ? IconArrowUp : IconArrowDown
  const fill = atEnd ? 0 : opening ? 1 : Math.min(1, progress)
  return (
    <div className="reader-card reader-next-chapter-hint" data-state={state} data-leaving={leaving || undefined}>
      <span className="reader-ring" aria-hidden>
        <svg className="reader-ring-svg" viewBox="0 0 36 36">
          <circle className="reader-ring-track" cx="18" cy="18" r={RING_RADIUS} />
          <circle className="reader-ring-fill" cx="18" cy="18" r={RING_RADIUS} strokeDasharray={RING_LENGTH} strokeDashoffset={RING_LENGTH * (1 - fill)} />
        </svg>
        <Glyph size={16} className="reader-ring-glyph" data-spin={spinning || undefined} />
      </span>
      <div className="reader-card-text">{eyebrow && <span className="reader-card-eyebrow">{eyebrow}</span>}<span className="reader-card-title">{title}</span></div>
    </div>
  )
}
