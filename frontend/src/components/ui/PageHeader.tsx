import { useLayoutEffect, useRef, type ReactNode, type Ref } from 'react'
import { ActionIcon, Button, Group, Stack, Text, Title } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { Link } from 'react-router-dom'
import { IconChevronDown, type Icon } from '../../lib/icons'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { OverflowButton } from './OverflowButton'
import { Tooltip } from './Tooltip'
import { Menu } from './Menu'

/** One thing a page's header offers. The page says what it is; the header draws it for the width. */
export interface HeaderAction {
  id: string
  label: string
  icon: Icon
  onClick?: () => void
  to?: string
  /** What its menu holds, for a button that opens one. Not for an action a phone keeps behind "...". */
  menu?: ReactNode
  menuWidth?: number
  /** The page's main action, filled on a phone. At most one. */
  primary?: boolean
  loading?: boolean
  disabled?: boolean
  /** Why it can't be used. The button then stays reachable and says so. */
  reason?: string
  /** Where it goes on a phone: a button with its word, an icon, or behind "..." (the default). */
  phone?: 'button' | 'icon' | 'more'
  /** Only an icon on a wide window too, for a way to another page. */
  wide?: 'icon'
  /** Its look on a wide window. The main action is filled there unless this says otherwise. */
  variant?: 'default' | 'light'
  /** What it does, on hover, where the label alone leaves it open. */
  title?: string
  danger?: boolean
  ref?: Ref<HTMLButtonElement>
}

// Typed as nothing in particular: spread into a Mantine control, its props would take the control's own type along.
const linkTo = (to: string | undefined): object => (to ? { component: Link, to } : {})

/** One action as a button, for a header or for the page bar (`size="xs"`). */
export function HeaderActionButton({
  action,
  size,
  look = 'wide',
}: {
  action: HeaderAction
  size?: 'xs'
  look?: 'wide' | 'button' | 'icon'
}) {
  const { icon: Glyph, label, to, menu, loading, reason, ref } = action
  const iconOnly = look === 'icon' || (look === 'wide' && action.wide === 'icon')
  const disabled = !reason && action.disabled
  const variant = action.primary && look !== 'wide' ? 'filled' : (action.variant ?? (action.primary ? 'filled' : 'default'))
  const link = linkTo(!reason && !disabled ? to : undefined)
  const press = {
    onClick: reason ? undefined : action.onClick,
    'aria-disabled': reason ? true : undefined,
    'data-disabled': reason ? true : undefined,
  }
  const tip = reason ?? action.title

  const control = iconOnly ? (
    <Tooltip label={tip ?? label}>
      <ActionIcon
        ref={ref}
        variant={variant}
        size={size === 'xs' ? 30 : 'input-sm'}
        aria-label={label}
        loading={loading}
        disabled={disabled}
        {...link}
        {...press}
      >
        <Glyph size={size === 'xs' ? 16 : 18} />
      </ActionIcon>
    </Tooltip>
  ) : (
    <Button
      ref={ref}
      className={action.primary ? 'page-header-primary' : undefined}
      variant={variant}
      size={size}
      leftSection={<Glyph size={16} />}
      rightSection={menu ? <IconChevronDown size={16} /> : undefined}
      aria-label={action.primary ? label : undefined}
      data-tip={reason}
      title={reason ? undefined : action.title}
      loading={loading}
      disabled={disabled}
      {...link}
      {...press}
    >
      {label}
    </Button>
  )

  if (!menu || reason) return control
  return (
    <Menu position="bottom-end" withinPortal width={action.menuWidth}>
      <Menu.Target>{control}</Menu.Target>
      <Menu.Dropdown>{menu}</Menu.Dropdown>
    </Menu>
  )
}

function PhoneActions({ items, title }: { items: HeaderAction[]; title: ReactNode }) {
  const { t } = useLingui()
  const icons = items.filter((a) => a.phone === 'icon')
  const buttons = items.filter((a) => a.phone === 'button')
  const more = items.filter((a) => a.phone === undefined || a.phone === 'more')
  return (
    <>
      {icons.map((a) => (
        <HeaderActionButton key={a.id} action={a} look="icon" />
      ))}
      {buttons.map((a) => (
        <HeaderActionButton key={a.id} action={a} look="button" />
      ))}
      {more.length > 0 && (
        <Menu position="bottom-end" withinPortal sheetTitle={title}>
          <Menu.Target>
            <OverflowButton variant="default" size="input-sm" aria-label={t`More actions`} />
          </Menu.Target>
          <Menu.Dropdown>
            {more.map(({ id, icon: Glyph, label, to, onClick, loading, disabled, reason, danger }) => {
              const off = disabled || loading || reason !== undefined
              return (
                <Menu.Item
                  key={id}
                  leftSection={<Glyph size={16} />}
                  color={danger ? 'var(--danger)' : undefined}
                  disabled={off}
                  onClick={onClick}
                  {...linkTo(off ? undefined : to)}
                >
                  {label}
                  {reason && (
                    <Text size="xs" c="var(--ink-4)">
                      {reason}
                    </Text>
                  )}
                </Menu.Item>
              )
            })}
          </Menu.Dropdown>
        </Menu>
      )}
    </>
  )
}

/**
 * Marks a phone's header whose actions don't fit beside the title's longest word, which depends on the
 * language and the text size as much as on the width. For `data-tight` CSS drops the main button's word; where
 * that isn't enough, `data-stacked` gives the actions a row of their own.
 */
function usePhoneRow(on: boolean) {
  const actions = useRef<HTMLDivElement>(null)
  useLayoutEffect(() => {
    const end = actions.current
    const row = end?.parentElement
    if (!on || !row) return
    const clear = () => {
      row.removeAttribute('data-tight')
      row.removeAttribute('data-stacked')
    }
    const fits = () => {
      const outer = row.getBoundingClientRect()
      const box = end.getBoundingClientRect()
      return box.right <= outer.right + 0.5 && box.left >= outer.left - 0.5
    }
    const wraps = () => end.clientHeight > 1.5 * Math.max(...[...end.children].map((el) => el.clientHeight))
    const measure = () => {
      clear()
      if (fits()) return
      row.setAttribute('data-tight', '')
      if (fits()) return
      clear()
      row.setAttribute('data-stacked', '')
      // On a row of their own they stay on one, if the main action's icon alone makes that fit.
      if (!wraps()) return
      row.setAttribute('data-tight', '')
      if (wraps()) row.removeAttribute('data-tight')
    }
    const resize = new ResizeObserver(measure)
    for (const el of [row, end, row.querySelector('h1')]) if (el) resize.observe(el)
    measure()
    return () => {
      resize.disconnect()
      clear()
    }
  }, [on])
  return actions
}

/**
 * Consistent page header: title (+ optional description) on the left, actions
 * on the right. `compact` is the tighter header for operational pages, where the
 * content below is the point. The title row is the same height on every page
 * whatever its actions, so titles share a baseline when you switch pages.
 *
 * `items` are the actions as data. A wide window shows them all in their order; a phone keeps one row
 * where the title fits beside it, with icons first, then at most one button, then "..." for the rest. `actions` takes anything else and
 * stands before them.
 */
export function PageHeader({
  title,
  description,
  actions,
  items,
  compact,
  className,
  ref,
}: {
  title: ReactNode
  description?: ReactNode
  actions?: ReactNode
  items?: HeaderAction[]
  compact?: boolean
  className?: string
  ref?: Ref<HTMLDivElement>
}) {
  const phone = usePhoneWidth()
  const offers = Boolean(actions) || (items !== undefined && items.length > 0)
  const oneRow = phone && items !== undefined && offers
  const row = usePhoneRow(phone && offers)
  const heading = (
    <Stack gap={2} style={{ minWidth: 0 }} className="page-header-title">
      <Title order={1}>{title}</Title>
      {description && (
        <Text size="sm" c="var(--ink-3)" maw={620}>
          {description}
        </Text>
      )}
    </Stack>
  )

  return (
    <Group
      ref={ref}
      className={className ? `page-header ${className}` : 'page-header'}
      data-compact={compact || undefined}
      justify="space-between"
      align="flex-start"
      wrap="wrap"
      gap="sm"
      mb="lg"
    >
      {heading}
      {offers && (
        <Group ref={row} gap="xs" className="page-header-actions" data-one-row={oneRow || undefined}>
          {actions}
          {items &&
            (phone ? <PhoneActions items={items} title={title} /> : items.map((a) => <HeaderActionButton key={a.id} action={a} />))}
        </Group>
      )}
    </Group>
  )
}
