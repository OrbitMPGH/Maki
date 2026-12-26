import '../../styles/list-toolbar.css'
import { useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import { ActionIcon, Button, Stack, UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { plural } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconFilter, IconX } from '../../lib/icons'
import { formatNumber } from '../../format'
import { LazyOverlay } from '../LazyOverlay'
import { CountIndicator } from './CountIndicator'
import { ModalFooter, ModalHeading } from './ModalShell'
import { MODAL_SIZE } from './modalSizes'
import { SearchInput } from './SearchInput'
import { TagChip } from './TagChip'
import { ToolbarMenuButton } from './viewPrefs'
import { Menu } from './Menu'
import { Modal } from './Modal'

export interface ListToolbarProps {
  /** Accessible name of the toolbar. */
  label: string
  search?: {
    value: string
    onChange: (value: string) => void
    onClear: () => void
    placeholder: string
    /** Accessible name; the placeholder when left out. */
    label?: string
    /** The text is waiting for its results. */
    pending?: boolean
  }
  /**
   * `FilterMenuButton`s and toggles, in reading order. On a phone they open from one Filters button.
   * With `onOpenFilters` they stand beside that button, and on a phone they are left out.
   */
  filters?: ReactNode
  /** How many of them are set, for the phone button's badge. */
  filterCount?: number
  /** Library has a panel of its own: then Filters is a button at every width. */
  onOpenFilters?: () => void
  /** "116 of 221". */
  count?: ReactNode
  /** How many rows are left, for the button under the filters on a phone. */
  shown?: number
  sort?: ReactNode
  view?: ReactNode
  /** Stays visible at every width: Select in Chapters, the dice in Library. */
  tools?: ReactNode
  /** `Menu` items behind "...". */
  more?: ReactNode
  /** Items that join "..." only on a phone, where they stand in for sort and view. Without them those stay in the row. */
  morePhone?: ReactNode
  /** What is set, as `FilterChip`s. The row exists only while there are some. */
  chips?: ReactNode
  /** Clears everything set. Drawn after the chips. */
  onClear?: () => void
  className?: string
}

/**
 * The one toolbar every list has: search and filters at the start, then count, sort, view, tools and
 * "..." at the end. A list leaves out what it doesn't have and nothing else changes its place. It
 * knows nothing about a selection, so it stays usable while rows are being picked.
 */
export function ListToolbar({
  label,
  search,
  filters,
  filterCount: activeFilterCount = 0,
  onOpenFilters,
  count,
  shown,
  sort,
  view,
  tools,
  more,
  morePhone,
  chips,
  onClear,
  className,
}: ListToolbarProps) {
  const { t } = useLingui()
  const phone = useMediaQuery('(max-width: 47.9375em)', false, { getInitialValueInEffect: false })
  const [filtersOpen, setFiltersOpen] = useState(false)
  const root = useRef<HTMLDivElement>(null)

  // A chip taken off with the keyboard goes together with the focus on it: hand that to the next one.
  const refocus = useRef(false)
  useLayoutEffect(() => {
    if (!refocus.current) return
    refocus.current = false
    if (document.activeElement && document.activeElement !== document.body) return
    root.current?.querySelector<HTMLElement>('.list-toolbar-chips button, input, button')?.focus()
  }, [chips])

  const openFilters = onOpenFilters ?? (() => setFiltersOpen(true))
  const folded = phone && Boolean(morePhone)
  const countShown = count != null && count !== false
  const shownText = shown == null ? null : formatNumber(shown)

  return (
    <div ref={root} role="toolbar" aria-label={label} className={className ? `list-toolbar ${className}` : 'list-toolbar'}>
      <div className="list-toolbar-row">
        {search && (
          <div className="list-toolbar-search">
            <SearchInput
              data-toolbar-search=""
              value={search.value}
              onChange={(e) => search.onChange(e.currentTarget.value)}
              onClear={search.onClear}
              placeholder={search.placeholder}
              aria-label={search.label ?? search.placeholder}
            />
            {search.pending && <span className="catalogue-search-progress list-toolbar-pending" aria-hidden />}
          </div>
        )}
        {phone
          ? (filters || onOpenFilters) && (
              <CountIndicator count={activeFilterCount}>
                <ActionIcon
                  size="input-sm"
                  variant={activeFilterCount > 0 ? 'light' : 'default'}
                  aria-haspopup="dialog"
                  aria-label={
                    activeFilterCount > 0
                      ? plural(activeFilterCount, { one: 'Filters, # active', other: 'Filters, # active' })
                      : t`Filters`
                  }
                  onClick={openFilters}
                >
                  <IconFilter size={16} />
                </ActionIcon>
              </CountIndicator>
            )
          : onOpenFilters && (
              // The chips under the bar name each filter that is set, so the button carries no count.
              <UnstyledButton
                className="filter-bar-button"
                data-active={activeFilterCount > 0 || undefined}
                aria-haspopup="dialog"
                onClick={onOpenFilters}
              >
                <IconFilter size={16} aria-hidden className="filter-bar-button-icon" />
                <Trans>Filters</Trans>
              </UnstyledButton>
            )}
        {!phone && filters}
        <div className="list-toolbar-end">
          {!phone && countShown && <span className="list-toolbar-count">{count}</span>}
          {!folded && sort}
          {!folded && view}
          {tools}
          {(more || folded) && (
            <Menu position="bottom-end" withinPortal>
              <Menu.Target>
                <ToolbarMenuButton />
              </Menu.Target>
              <Menu.Dropdown className="list-toolbar-menu">
                {folded && morePhone}
                {folded && more && <Menu.Divider />}
                {more}
              </Menu.Dropdown>
            </Menu>
          )}
        </div>
      </div>
      {(chips || (phone && countShown)) && (
        <div className="list-toolbar-below">
          {phone && countShown && <span className="list-toolbar-count">{count}</span>}
          {chips && (
            <div
              className="list-toolbar-chips"
              onClickCapture={(e: MouseEvent) => {
                refocus.current = e.detail === 0
              }}
            >
              {chips}
              {onClear && (
                <Button size="compact-xs" variant="subtle" color="var(--neutral)" leftSection={<IconX size={16} />} onClick={onClear}>
                  <Trans>Clear</Trans>
                </Button>
              )}
            </div>
          )}
        </div>
      )}
      <LazyOverlay open={phone && filtersOpen}>
        {/* No `onExited`: with motion off it unmounts the window before focus is back on the button. */}
        {(committed) => (
          <Modal
            opened={committed && phone && filtersOpen}
            onClose={() => setFiltersOpen(false)}
            // A filter applies as it is set.
            dirty={false}
            size={MODAL_SIZE.narrow}
            title={<ModalHeading title={t`Filters`} />}
          >
            <Stack gap="xs" className="list-toolbar-filters">
              {filters}
            </Stack>
            <ModalFooter>
              <Button onClick={() => setFiltersOpen(false)}>
                {shownText == null ? <Trans>Done</Trans> : <Trans>Show {shownText}</Trans>}
              </Button>
            </ModalFooter>
          </Modal>
        )}
      </LazyOverlay>
    </div>
  )
}

/** One filter that is set, taken off with a press. */
export function FilterChip({ label: filterLabel, onRemove }: { label: string; onRemove: () => void }) {
  const { t } = useLingui()
  return (
    <TagChip active aria-pressed={undefined} aria-label={t`Remove filter: ${filterLabel}`} onClick={onRemove}>
      {filterLabel}
      <IconX size={12} aria-hidden />
    </TagChip>
  )
}
