import type { CSSProperties } from 'react'
import { VisuallyHidden } from '@mantine/core'
import { useLabel } from '../../i18n-context'
import { seriesStatusGlyph, seriesStatusVisual, statusColor, statusOnColor } from '../ui/status'

export function StatusMark({ status, word = true }: { status: string; word?: boolean }) {
  const label = useLabel()
  const visual = seriesStatusVisual(status)
  const Glyph = seriesStatusGlyph(status)
  return (
    <span className="discover-sub-state status-mark" title={word ? undefined : label(visual.label)}>
      <span className="discover-sub-disc" style={{ '--tone': statusColor(visual.color), '--tone-on': statusOnColor(visual.color) } as CSSProperties} aria-hidden>
        <Glyph size={10} />
      </span>
      {word ? <span className="discover-sub-word">{label(visual.label)}</span> : <VisuallyHidden>{label(visual.label)}</VisuallyHidden>}
    </span>
  )
}
