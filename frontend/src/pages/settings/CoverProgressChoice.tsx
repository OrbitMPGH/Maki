import '../../styles/appearance-picker.css'
import '../../styles/settings-preferences.css'
import type { CSSProperties } from 'react'
import { UnstyledButton } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import type { UiSettings } from '../../api/hooks'
import { useSeriesLookup } from '../../api/seriesLookup'
import type { SettingControlProps } from '../../components/settings/SettingRow'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { seriesStatusGlyph, seriesStatusVisual, statusColor, statusOnColor } from '../../components/ui/status'
import type { CardProgressMode } from '../../lib/cardProgress'
import { smallCoverUrl } from '../../lib/coverSrcSet'
import { coverWaitStyle } from '../../lib/thumbhash'
import { IconCheck } from '../../lib/icons'
import { onRovingKeyDown } from '../../lib/rovingFocus'
import { useImageReveal } from '../../lib/useImageReveal'

type CardProgress = NonNullable<UiSettings['cardProgress']>

/** Where a cover shows what was read, each choice as a cover of the reader's own library drawn that way. */
export function CoverProgressChoice({
  value,
  automatic,
  onChange,
  disabled,
  ...attrs
}: SettingControlProps & {
  value: CardProgress
  /** What Automatic is showing now. */
  automatic: CardProgressMode
  onChange: (value: CardProgress) => void
}) {
  const { t } = useLingui()
  const { data: library } = useSeriesLookup()
  const cover = library?.find((s) => !s.archived && s.coverUrl)?.coverUrl ?? null
  const options: { value: CardProgress; label: string }[] = [
    { value: 'auto', label: t`Automatic` },
    { value: 'downloads', label: t`Ring` },
    { value: 'reading', label: t`Bar` },
  ]
  return (
    <div className="cover-choices" role="radiogroup" onKeyDown={onRovingKeyDown} {...attrs}>
      {options.map((o) => {
        const active = o.value === value
        return (
          <UnstyledButton
            key={o.value}
            role="radio"
            aria-checked={active}
            tabIndex={active ? 0 : -1}
            className="ground-tile"
            data-active={active || undefined}
            disabled={disabled}
            onClick={() => onChange(o.value)}
          >
            <span className="ground-tile-screen" aria-hidden>
              <CoverSample cover={cover} mode={o.value === 'auto' ? automatic : o.value} />
            </span>
            <span className="ground-tile-name">
              <span className="ground-tile-check" aria-hidden>
                <IconCheck size={10} />
              </span>
              {o.label}
            </span>
          </UnstyledButton>
        )
      })}
    </div>
  )
}

/** A library card's own parts without its words: 24 read of 40 downloaded of 50 wanted. */
function CoverSample({ cover, mode }: { cover: string | null; mode: CardProgressMode }) {
  const src = smallCoverUrl(cover)
  const reveal = useImageReveal(src)
  const status = seriesStatusVisual('Ongoing')
  const Glyph = seriesStatusGlyph('Ongoing')
  const reading = mode === 'reading'
  return (
    <span className="cover-poster" style={coverWaitStyle(cover)}>
      {src ? <img {...reveal} src={src} alt="" /> : <span className="cover-placeholder" />}
      <span className="cover-scrim" />
      <span className="cover-meta">
        <ProgressBar kind={reading ? 'read' : 'disk'} value={reading ? 24 : 40} max={50} rest={reading ? 16 : 10} className="cover-bar" />
      </span>
      <span className="cover-corners">
        <span className="cover-corner cover-corner-right">
          <span
            className="cover-state"
            data-tone="status"
            data-read={reading ? undefined : 'part'}
            style={
              {
                '--tone': statusColor(status.color),
                '--tone-on': statusOnColor(status.color),
                '--ring-pct': '60%',
              } as CSSProperties
            }
          >
            <Glyph size={13} />
          </span>
        </span>
      </span>
    </span>
  )
}
