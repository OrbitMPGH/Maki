import { type RefObject, useCallback, useRef, useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconArrowsMaximize } from '../../lib/icons'

/**
 * Shared reveal and enlarge state for a Last pages surface (series page or Home). Keeps mature
 * reveal per visit and resets both whenever the series changes.
 */
export function useLastPagesSurface(seriesId: number, rating: string | null) {
  const [revealedSeries, setRevealedSeries] = useState<number | null>(null)
  const [enlargedSeries, setEnlargedSeries] = useState<number | null>(null)
  const originRef = useRef<HTMLDivElement | null>(null)
  const enlargeBtnRef = useRef<HTMLButtonElement>(null)

  const revealed = rating === null || revealedSeries === seriesId
  const enlarged = revealed && enlargedSeries === seriesId

  const reveal = useCallback(() => setRevealedSeries(seriesId), [seriesId])
  const openEnlarged = useCallback(() => setEnlargedSeries(seriesId), [seriesId])
  const closeEnlarged = useCallback((refocus = true) => {
    setEnlargedSeries(null)
    if (refocus) requestAnimationFrame(() => enlargeBtnRef.current?.focus())
  }, [])

  return {
    revealed,
    enlarged,
    originRef,
    enlargeBtnRef,
    reveal,
    openEnlarged,
    closeEnlarged,
  }
}

/** Quiet header chip to open the enlarged Last pages view, matching Hide and Close beside it. */
export function EnlargeLastPagesChip({
  buttonRef,
  onClick,
  onPreload,
}: {
  buttonRef?: RefObject<HTMLButtonElement | null>
  onClick: () => void
  onPreload?: () => void
}) {
  const { t } = useLingui()
  return (
    <button
      ref={buttonRef}
      type="button"
      className="m-chip quiet"
      aria-label={t`Enlarge last pages`}
      onPointerEnter={onPreload}
      onFocus={onPreload}
      onClick={onClick}
    >
      <IconArrowsMaximize size={13} aria-hidden />
      <Trans>Enlarge</Trans>
    </button>
  )
}
