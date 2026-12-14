import { Trans } from '@lingui/react/macro'
import { IconSearch } from '../lib/icons'
import { ariaKeyShortcuts, useShortcutBindings } from '../lib/shortcuts'
import { useFormatCombo } from '../lib/shortcutLabels'
import { warmCommandPalette } from './commandPaletteChunk'

/** The search pill. `icon` is the bare glass the phone's top bar has room for. */
export function CommandPaletteTrigger({
  onOpen,
  variant = 'bar',
}: {
  onOpen: () => void
  variant?: 'bar' | 'icon'
}) {
  const searchKeys = useShortcutBindings()['app.search']
  const searchKey = searchKeys[0]
  const formatCombo = useFormatCombo()
  return (
    <button
      type="button"
      className={
        variant === 'icon'
          ? 'command-palette-trigger command-palette-trigger-icon'
          : 'command-palette-trigger'
      }
      onClick={onOpen}
      onPointerEnter={warmCommandPalette}
      onFocus={warmCommandPalette}
      onTouchStart={warmCommandPalette}
      aria-keyshortcuts={searchKeys.length > 0 ? ariaKeyShortcuts(searchKeys) : undefined}
    >
      <IconSearch size={variant === 'icon' ? 19 : 16} />
      <span className="command-palette-trigger-label">
        <Trans>Search</Trans>
      </span>
      {searchKey && <span className="command-palette-trigger-kbd">{formatCombo(searchKey, { compact: true })}</span>}
    </button>
  )
}
