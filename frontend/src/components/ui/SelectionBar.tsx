import { memo, useEffect, useRef, useState, type ReactNode, type RefObject } from 'react'
import { Loader, Portal, UnstyledButton } from '@mantine/core'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconChevronDown, IconDotsVertical, IconTrash, IconX, type Icon } from '../../lib/icons'
import { announce } from '../../lib/announce'
import { DUR, pacedMs } from '../../lib/motion'
import { useBottomEdge } from '../../lib/pageEdges'
import { useTabState } from '../../lib/tabStage'
import { OVERLAYS, TEXT_FIELDS } from './escapeClaims'
import '../../styles/selection-bar.css'
import { Menu } from './Menu'

export interface SelectionAction {
  key: string
  label: string
  /** One word for it, where a phone has the words under the icons. The button keeps its full name. */
  short?: string
  icon: Icon
  onRun: () => void
  loading?: boolean
  /** Why it can't run now. The button stays reachable and says this. */
  reason?: string
}

export interface SelectionBarProps {
  /** Select mode is on, or something is picked on a page without one. The bar slides out after it ends. */
  open: boolean
  /** Which column of the page it is centred in: `full` for a page that fills its gutters. */
  column?: 'full' | 'wide'
  /** Accessible name: "Selected series". */
  label: string
  count: number
  /** Says the count where "# selected" doesn't fit: "1 series, 11 files". */
  countLabel?: string
  /** Picks the list doesn't show. The words after the count, and a button when `onShowPicks` is given. */
  hidden?: number
  showingPicks?: boolean
  onShowPicks?: () => void
  /** Plain words after the count, for a list that can't know what is hidden. */
  countNote?: string
  /** "All 89", "All 50 on this page". Pressed when everything shown is picked. */
  all: { label: string; pressed: boolean; onToggle: () => void; menu?: SelectionAction[] }
  /** Before the count: Library's stack of covers. */
  lead?: ReactNode
  /** In order of use. As many as fit stand in the bar, at most four, the rest lead the menu. */
  actions: SelectionAction[]
  /** Behind "...", in groups. */
  more?: SelectionAction[][]
  /** Between the menu and the line, for the gentler way out beside a red one. In the menu when room is short. */
  last?: SelectionAction
  /** Red, at the end behind a line. Several open as a menu. */
  danger?: SelectionAction[]
  /** An action is running: nothing else can start, and the bar can't close. */
  busy?: boolean
  /** Done, the X and Escape. `restoreFocus` when the focus was in the bar. */
  onClose: (restoreFocus: boolean) => void
  /** An open window or panel of the page keeps Escape for itself. */
  escapeOff?: boolean
}

const IN_BAR = 4

function BottomEdge({ dock }: { dock: RefObject<HTMLElement | null> }) {
  useBottomEdge('selection-bar', dock)
  return null
}

function BarButton({ action, slot, danger, busy }: { action: SelectionAction; slot?: number | 'last'; danger?: boolean; busy?: boolean }) {
  const { label, short, icon: ActionIcon, onRun, loading, reason } = action
  const off = Boolean(reason) || (busy && !loading)
  return (
    <UnstyledButton
      className="selection-bar-button"
      data-slot={slot}
      data-action={action.key}
      data-danger={danger || undefined}
      data-off={off || undefined}
      aria-label={label}
      aria-disabled={off || loading || undefined}
      aria-busy={loading || undefined}
      data-tip={reason}
      onClick={off || loading ? undefined : onRun}
    >
      {loading ? <Loader size={16} color="currentColor" aria-hidden /> : <ActionIcon size={16} aria-hidden />}
      <span className="selection-bar-button-label">
        {short ? (
          <>
            <span>{label}</span>
            <span className="selection-bar-button-short">{short}</span>
          </>
        ) : (
          label
        )}
      </span>
      {!reason && <span className="selection-bar-button-tip" data-tip={label} aria-hidden />}
    </UnstyledButton>
  )
}

function MenuEntry({ action, danger }: { action: SelectionAction; danger?: boolean }) {
  const { label, icon: ActionIcon, onRun, reason } = action
  return (
    <Menu.Item
      leftSection={<ActionIcon size={16} />}
      color={danger ? 'var(--danger)' : undefined}
      aria-disabled={reason ? true : undefined}
      data-disabled={reason ? true : undefined}
      data-tip={reason}
      closeMenuOnClick={!reason}
      onClick={reason ? undefined : onRun}
    >
      {label}
    </Menu.Item>
  )
}

type ContentProps = Omit<SelectionBarProps, 'escapeOff' | 'column'>

/** Stops following its props once select mode is off, so the bar leaves with the count it had. */
const BarContent = memo(
  function BarContent({
    label,
    count,
    countLabel,
    hidden = 0,
    showingPicks,
    onShowPicks,
    countNote,
    all,
    lead,
    actions,
    more = [],
    last,
    danger = [],
    busy,
    onClose,
  }: ContentProps) {
    const { t } = useLingui()
    const bar = useRef<HTMLDivElement>(null)
    /** The actions the width keeps out of the bar, looked up when the menu opens. */
    const [overflow, setOverflow] = useState<SelectionAction['key'][]>([])
    const inBar = actions.slice(0, IN_BAR)
    const groups = more.filter((group) => group.length > 0)
    const inMenu = actions.filter((action, i) => i >= IN_BAR || overflow.includes(action.key))
    const lastInMenu = last && overflow.includes(last.key) ? last : undefined
    const hasActions = actions.length > 0 || groups.length > 0 || Boolean(last)
    const none = count === 0
    // One of the menu's actions is running: its own button isn't in the bar to show it.
    const menuLoading = [...actions.slice(IN_BAR), ...groups.flat()].some((action) => action.loading)
    const countText = countLabel ?? plural(count, { one: '# selected', other: '# selected' })
    const hiddenText = plural(hidden, { one: '# hidden', other: '# hidden' })

    return (
      <div className="selection-bar" role="toolbar" aria-label={label} ref={bar} data-lead={lead ? '' : undefined}>
        <UnstyledButton
          className="selection-bar-button selection-bar-close"
          aria-label={t`Done`}
          disabled={busy}
          onClick={() => onClose(true)}
        >
          <IconX size={16} aria-hidden />
        </UnstyledButton>
        {lead}
        <span className="selection-bar-count tnum">
          {hidden > 0 ? (
            <Trans>
              {countText},{' '}
              {onShowPicks ? (
                <UnstyledButton
                  className="selection-bar-hidden"
                  aria-pressed={Boolean(showingPicks)}
                  data-tip={showingPicks ? t`Back to the list` : t`Show only what is selected`}
                  onClick={onShowPicks}
                >
                  {hiddenText}
                </UnstyledButton>
              ) : (
                hiddenText
              )}
            </Trans>
          ) : (
            countText
          )}
          {countNote && <span className="selection-bar-note">{countNote}</span>}
        </span>
        <span className="selection-bar-all">
          <UnstyledButton
            className="selection-bar-button"
            data-text
            aria-pressed={all.pressed}
            disabled={busy}
            onClick={all.onToggle}
          >
            {all.label}
          </UnstyledButton>
          {all.menu && all.menu.length > 0 && (
            <Menu position="top-start" withinPortal>
              <Menu.Target>
                <UnstyledButton className="selection-bar-button selection-bar-caret" aria-label={t`Choose what to select`} disabled={busy}>
                  <IconChevronDown size={16} aria-hidden />
                </UnstyledButton>
              </Menu.Target>
              <Menu.Dropdown>
                {all.menu.map((action) => (
                  <MenuEntry key={action.key} action={action} />
                ))}
              </Menu.Dropdown>
            </Menu>
          )}
        </span>
        {(hasActions || danger.length > 0) && <span className="selection-bar-line" aria-hidden />}
        {none ? (
          <span className="selection-bar-hint">
            <span data-for="mouse">
              <Trans>Click to pick, Shift-click for a run</Trans>
            </span>
            <span data-for="touch">
              <Trans>Tap to pick</Trans>
            </span>
          </span>
        ) : (
          <>
            {inBar.map((action, i) => (
              <BarButton key={action.key} action={action} slot={i + 1} busy={busy} />
            ))}
            {hasActions && (
              <Menu
                position="top-end"
                withinPortal
                sheetTitle={countText}
                onOpen={() =>
                  setOverflow(
                    [...(bar.current?.querySelectorAll<HTMLElement>('.selection-bar-button[data-slot]') ?? [])]
                      .filter((el) => el.getClientRects().length === 0)
                      .map((el) => el.dataset.action ?? ''),
                  )
                }
              >
                <Menu.Target>
                  <UnstyledButton
                    className="selection-bar-button selection-bar-more"
                    // Nothing of its own to hold: it is only there while the width keeps actions out.
                    data-overflow-only={
                      actions.length <= IN_BAR && groups.length === 0 ? (last ? 'last' : actions.length) : undefined
                    }
                    aria-label={t`More actions`}
                    aria-busy={menuLoading || undefined}
                    disabled={busy}
                  >
                    {menuLoading ? (
                      <Loader size={16} color="currentColor" aria-hidden />
                    ) : (
                      <IconDotsVertical size={19} aria-hidden />
                    )}
                    <span className="selection-bar-button-label">
                      <Trans>More</Trans>
                    </span>
                  </UnstyledButton>
                </Menu.Target>
                <Menu.Dropdown>
                  {inMenu.map((action) => (
                    <MenuEntry key={action.key} action={action} />
                  ))}
                  {groups.map((group, i) => [
                    (i > 0 || inMenu.length > 0) && <Menu.Divider key={`line-${group[0].key}`} />,
                    ...group.map((action) => <MenuEntry key={action.key} action={action} />),
                  ])}
                  {lastInMenu && inMenu.length + groups.length > 0 && <Menu.Divider />}
                  {lastInMenu && <MenuEntry action={lastInMenu} />}
                </Menu.Dropdown>
              </Menu>
            )}
            {last && <BarButton action={last} slot="last" busy={busy} />}
            {danger.length > 0 && hasActions && <span className="selection-bar-line" aria-hidden />}
            {danger.length === 1 && <BarButton action={danger[0]} danger busy={busy} />}
            {danger.length > 1 && (
              <Menu position="top-end" withinPortal>
                <Menu.Target>
                  <UnstyledButton
                    className="selection-bar-button"
                    data-danger
                    aria-label={t`Remove`}
                    aria-busy={danger.some((action) => action.loading) || undefined}
                    disabled={busy}
                  >
                    {danger.some((action) => action.loading) ? (
                      <Loader size={16} color="currentColor" aria-hidden />
                    ) : (
                      <IconTrash size={16} aria-hidden />
                    )}
                    <span className="selection-bar-button-label">
                      <Trans>Remove</Trans>
                    </span>
                    <IconChevronDown size={16} aria-hidden />
                  </UnstyledButton>
                </Menu.Target>
                <Menu.Dropdown>
                  {danger.map((action) => (
                    <MenuEntry key={action.key} action={action} danger />
                  ))}
                </Menu.Dropdown>
              </Menu>
            )}
          </>
        )}
      </div>
    )
  },
  (_, next) => !next.open,
)

/**
 * The one bar for acting on several rows, at the bottom of the window. It says how many are picked and
 * how many of them the list doesn't show, because every action takes all of them.
 *
 * Escape closes it, unless a text field, a window or a menu owns the key.
 */
export function SelectionBar({ column = 'wide', escapeOff, ...props }: SelectionBarProps) {
  // The bar goes with its tab, before the tab's body has faded out.
  const here = useTabState() === 'here'
  const content = { ...props, open: props.open && here }
  const { open, count, countLabel, hidden = 0, busy, onClose } = content
  const { t } = useLingui()
  const dock = useRef<HTMLDivElement>(null)
  const [mounted, setMounted] = useState(open)
  if (open && !mounted) setMounted(true)

  useEffect(() => {
    if (open || !mounted) return
    const id = window.setTimeout(() => setMounted(false), pacedMs(DUR.medium))
    return () => window.clearTimeout(id)
  }, [open, mounted])

  useEffect(() => {
    if (!open || escapeOff || busy) return
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key !== 'Escape' || e.defaultPrevented || e.isComposing) return
      const target = e.target instanceof Element ? e.target : null
      if (target?.matches(TEXT_FIELDS) || target?.closest(OVERLAYS) || document.querySelector(OVERLAYS)) return
      onClose(Boolean(target && dock.current?.contains(target)))
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [open, escapeOff, busy, onClose])

  // Said once a run of quick changes has settled, and not when the mode starts with nothing picked.
  const countText = countLabel ?? plural(count, { one: '# selected', other: '# selected' })
  const hiddenText = plural(hidden, { one: '# hidden', other: '# hidden' })
  const spoken = hidden > 0 ? t`${countText}, ${hiddenText}` : countText
  const said = useRef('')
  useEffect(() => {
    if (!open) {
      said.current = ''
      return
    }
    if (said.current === spoken || (count === 0 && !said.current)) return
    const id = window.setTimeout(() => {
      said.current = spoken
      announce(spoken)
    }, 300)
    return () => window.clearTimeout(id)
  }, [open, spoken, count])

  if (!mounted) return null
  return (
    <Portal>
      <div ref={dock} className="selection-bar-dock" data-column={column} data-leaving={!open || undefined} inert={!open}>
        <BarContent {...content} />
      </div>
      {open && <BottomEdge dock={dock} />}
    </Portal>
  )
}
