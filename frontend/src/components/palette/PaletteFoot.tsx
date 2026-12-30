import { Trans } from '@lingui/react/macro'
import { useFormatCombo } from '../../lib/shortcutLabels'
import type { Row } from './rows'

/** What the keys do on the chosen row. */
export function PaletteFoot({ row, part, step }: { row: Row | undefined; part: number; step: boolean }) {
  const combo = useFormatCombo()
  const does = row?.parts[part]?.does
  const enter = combo('Enter')
  const ctrlEnter = combo('Mod+Enter', { compact: true })
  const escape = combo('Escape')
  return (
    <div className="palette-foot">
      {does && (
        <span>
          {does === 'read' ? (
            <Trans><kbd>{enter}</kbd> reads</Trans>
          ) : does === 'series' ? (
            <Trans><kbd>{enter}</kbd> opens the series</Trans>
          ) : does === 'do' ? (
            <Trans><kbd>{enter}</kbd> does it</Trans>
          ) : does === 'choose' ? (
            <Trans><kbd>{enter}</kbd> shows the choices</Trans>
          ) : (
            <Trans><kbd>{enter}</kbd> opens</Trans>
          )}
        </span>
      )}
      {row?.ctrl && row.ctrl.does !== does && (
        <span>
          {row.ctrl.does === 'read' ? (
            <Trans><kbd>{ctrlEnter}</kbd> reads</Trans>
          ) : (
            <Trans><kbd>{ctrlEnter}</kbd> opens the series</Trans>
          )}
        </span>
      )}
      {row && row.parts.length > 1 && (
        <span>
          <Trans><kbd>Tab</kbd> more</Trans>
        </span>
      )}
      <span className="palette-foot-end">
        {step ? <Trans><kbd>{escape}</kbd> goes back</Trans> : <Trans><kbd>{escape}</kbd> closes</Trans>}
      </span>
    </div>
  )
}
