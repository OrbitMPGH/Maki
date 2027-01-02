import '../../styles/reader'
import { ActionIcon, Anchor, FocusTrap } from '@mantine/core'
import { Link } from 'react-router-dom'
import { IconX } from '../../lib/icons'
import { useEffect, useMemo } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { reduceMotion } from '../../lib/a11yPrefs'
import { DUR, pacedMs } from '../../lib/motion'
import {
  SHORTCUT_ACTIONS,
  SHORTCUT_GROUP_LABELS,
  SHORTCUT_GROUPS,
  useShortcutBindings,
  type ShortcutGroup,
} from '../../lib/shortcuts'
import { useFormatCombo } from '../../lib/shortcutLabels'
import { useLinger } from './useLinger'

interface Shortcut {
  id: string
  keys: string[]
  label: string
}

const GROUPS = SHORTCUT_GROUPS.filter((group) => group !== 'app')
// Two stacks of about the same length. CSS columns can't split a group, so the sheet came out with
// one column nearly twice the other.
const LEFT: ShortcutGroup[] = ['pages', 'layout']
const COLUMNS = [GROUPS.filter((group) => LEFT.includes(group)), GROUPS.filter((group) => !LEFT.includes(group))]

function ShortcutSheetContent({
  opened,
  rtl,
  onClose,
}: {
  opened: boolean
  rtl: boolean
  onClose: () => void
}) {
  const { t, i18n } = useLingui()
  const bindings = useShortcutBindings()
  const formatCombo = useFormatCombo()
  // The trap moves focus into the sheet and keeps Tab inside it; this hands focus back to whatever
  // opened it, which is otherwise lost to the body.
  useEffect(() => {
    if (!opened) return
    const opener = document.activeElement as HTMLElement | null
    return () => opener?.focus?.()
  }, [opened])

  const columns = useMemo(() => {
    const groupOf = (group: ShortcutGroup) => {
      const items: Shortcut[] = SHORTCUT_ACTIONS.filter((action) => action.group === group).map((action) => ({
        id: action.id,
        label: i18n._(action.label),
        keys: bindings[action.id].map((combo) => formatCombo(combo, { rtl })),
      }))
      if (group === 'other')
        items.push({
          id: 'escape',
          label: t`Close what is open, then leave the reader`,
          keys: [formatCombo('Escape')],
        })
      return { title: i18n._(SHORTCUT_GROUP_LABELS[group]), items }
    }
    return COLUMNS.map((column) => column.map(groupOf))
  }, [bindings, formatCombo, rtl, i18n, i18n.locale, t])

  return (
    <div
      className="reader-shortcuts"
      data-leaving={!opened || undefined}
      aria-hidden={!opened || undefined}
      inert={!opened || undefined}
      onClick={opened ? onClose : undefined}
    >
      <FocusTrap active={opened}>
        <div
          className="reader-shortcuts-panel"
          role={opened ? 'dialog' : undefined}
          aria-modal={opened || undefined}
          aria-labelledby={opened ? 'reader-shortcuts-title' : undefined}
          tabIndex={-1}
          onClick={(event) => event.stopPropagation()}
        >
          <div className="reader-shortcuts-head">
            <h2 id="reader-shortcuts-title">
              <Trans>Keyboard shortcuts</Trans>
            </h2>
            <ActionIcon variant="subtle" color="gray" className="reader-end-quiet" onClick={onClose} aria-label={t`Close`}>
              <IconX size={16} />
            </ActionIcon>
          </div>
          <div className="reader-shortcuts-groups">
            {columns.map((groups, index) => (
              <div key={index} className="reader-shortcuts-column">
                {groups.map((group) => (
                  <section key={group.title}>
                    <h3>{group.title}</h3>
                    <dl>
                      {group.items.map((item) => (
                        <div key={item.id} className="reader-shortcuts-row">
                          <dt>{item.label}</dt>
                          <dd>
                            {item.keys.length === 0 ? (
                              <span className="reader-shortcuts-none">
                                <Trans>No key</Trans>
                              </span>
                            ) : (
                              item.keys.map((key) => <kbd key={key}>{key}</kbd>)
                            )}
                          </dd>
                        </div>
                      ))}
                    </dl>
                  </section>
                ))}
              </div>
            ))}
          </div>
          <div className="reader-shortcuts-foot">
            <Anchor component={Link} to="/settings?tab=reading&s=keyboard-shortcuts" size="sm">
              <Trans>Change keys</Trans>
            </Anchor>
          </div>
        </div>
      </FocusTrap>
    </div>
  )
}

/**
 * Every key the reader answers to, on one sheet. Opened with `?` or the keyboard button; the page
 * handles the keys, including Escape, so this only draws and takes the backdrop click.
 */
export default function ShortcutSheet({
  opened = true,
  rtl,
  onClose,
}: {
  opened?: boolean
  rtl: boolean
  onClose: () => void
}) {
  const mounted = useLinger(opened, reduceMotion() ? 0 : pacedMs(DUR.fast))
  if (!mounted) return null
  return <ShortcutSheetContent opened={opened} rtl={rtl} onClose={onClose} />
}
