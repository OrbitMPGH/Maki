import type { ReactNode } from 'react'
import { useLingui } from '@lingui/react/macro'
import { useLabel } from '../../i18n-context'
import { IconBooks, IconCalendar, IconDeviceTv } from '../../lib/icons'
import { ContentRatingChip } from '../ContentRatingChip'
import { seriesStatusVisual, statusToken } from '../ui/status'
import { Tooltip } from '../ui/Tooltip'

export function HeroChips({ status, contentRating, typeLabel, year, animeName, hasAnime, children }:  {
  status: string; contentRating: string | null | undefined; typeLabel: string | null; year?: number | null; hasAnime?: boolean;
  animeName?: string | null; children?: ReactNode;
}) {
  const { t } = useLingui()
  const label = useLabel()
  const state = seriesStatusVisual(status)
  const tone = statusToken(state.color)
  const animeLabel = animeName?.trim() || t`Has an anime adaptation`
  return (
    <div className="hero-chips">
      <span className="series-hero-status" style={{ color: `var(--${tone})`, background: `var(--${tone}-soft)` }}><state.Icon size={13} />{label(state.label)}</span>
      <ContentRatingChip rating={contentRating} />
      {(typeLabel || year != null) && (
        <span className="series-hero-status" data-quiet>
          {typeLabel ? <IconBooks size={13} /> : <IconCalendar size={13} />}
          {typeLabel}
          {year != null && <span className="hero-type-year" data-alone={typeLabel ? undefined : true}>{year}</span>}
          {hasAnime && (<Tooltip label={animeLabel}><span className="hero-anime-mark" role="img" aria-label={animeLabel} tabIndex={0}> <IconDeviceTv size={13} /> </span></Tooltip>)}
        </span>
      )}
      {children}
    </div>
  )
}
