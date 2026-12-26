import { Trans } from '@lingui/react/macro'
import { IconSearch } from '../lib/icons'
import { ariaKeyShortcuts, useShortcutBindings } from '../lib/shortcuts'
import { useFormatCombo } from '../lib/shortcutLabels'
import { warmCommandPalette } from './commandPaletteChunk'

/** The search pill. On a phone the bar at the bottom opens the palette (layout/PhoneBar). */
export function CommandPaletteTrigger({ onOpen }: { onOpen: () => void }) {
  const searchKeys = useShortcutBindings()['app.search']
  const searchKey = searchKeys[0]
  const formatCombo = useFormatCombo()
  return (
    <button
      type="button"
      className="command-palette-trigger"
      onClick={onOpen}
      onPointerEnter={warmCommandPalette}
      onFocus={warmCommandPalette}
      onTouchStart={warmCommandPalette}
      aria-keyshortcuts={searchKeys.length > 0 ? ariaKeyShortcuts(searchKeys) : undefined}
    >
      <IconSearch size={16} />
      <span className="command-palette-trigger-label">
        <Trans>Search</Trans>
      </span>
      {searchKey && <span className="command-palette-trigger-kbd">{formatCombo(searchKey, { compact: true })}</span>}
    </button>
  )
}
