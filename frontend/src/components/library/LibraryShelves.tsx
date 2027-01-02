import '../../styles/library-shelves.css'
import { useLayoutEffect, useRef, useState, type KeyboardEvent, type ReactNode, type RefObject } from 'react'
import { ActionIcon, Skeleton, VisuallyHidden } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import type { SavedFilterDto } from '../../api/types'
import { formatNumber } from '../../format'
import { useLabel } from '../../i18n-context'
import {
  IconArchive,
  IconArrowBackUp,
  IconBookmark,
  IconChevronLeft,
  IconChevronRight,
  IconDeviceFloppy,
  IconListDetails,
  IconPencil,
  IconPlus,
  IconStar,
  IconTrash,
} from '../../lib/icons'
import { ALL, shelfKey, type Shelf } from '../../lib/libraryShelves'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { scrollBehavior } from '../../lib/scrollBehavior'
import { Menu } from '../ui/Menu'
import { OverflowButton } from '../ui/OverflowButton'
import { readingStatusVisual, type ReadingStatus } from '../ui/status'
import { Tooltip } from '../ui/Tooltip'
import { revealShelf } from './shelfRow'

export interface SavedShelfActions {
  onRename: (filter: SavedFilterDto) => void
  onToggleDefault: (filter: SavedFilterDto) => void
  onMove: (filter: SavedFilterDto, by: -1 | 1) => void
  onDelete: (filter: SavedFilterDto) => void
  /** Stores what is set now in the open filter. */
  onSaveChanges: (filter: SavedFilterDto) => void
  /** Puts the open filter back as it is stored. */
  onRevert: (filter: SavedFilterDto) => void
}

export interface LibraryShelvesProps extends SavedShelfActions {
  ref?: RefObject<HTMLDivElement | null>
  open: Shelf
  loading?: boolean
  /** Null leaves every number out. */
  counts: { all: number; statuses: ReadonlyMap<string, number>; saved: ReadonlyMap<number, number> | undefined; archived: number } | null
  statuses: readonly ReadingStatus[]
  saved: readonly SavedFilterDto[]
  /** The open saved filter shows something else than what is stored. */
  changed: boolean
  hasArchived: boolean
  selecting: boolean
  onOpen: (shelf: Shelf) => void
  /** Leaves "+" out when absent. */
  onSaveNew?: () => void
  /** Something is set that "+" can save. */
  canSaveNew: boolean
}

/** Arrows, Home and End move between the shelves. They open nothing: Enter or Space does. */
function onKeyDown(e: KeyboardEvent<HTMLElement>) {
  const shelves = [...e.currentTarget.querySelectorAll<HTMLElement>('[data-shelf]')]
  const from = shelves.indexOf(e.target as HTMLElement)
  if (from < 0) return
  const forward = getComputedStyle(e.currentTarget).direction === 'rtl' ? 'ArrowLeft' : 'ArrowRight'
  let to: number
  if (e.key === 'Home') to = 0
  else if (e.key === 'End') to = shelves.length - 1
  else if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') to = from + (e.key === forward ? 1 : -1)
  else return
  e.preventDefault()
  const next = shelves[(to + shelves.length) % shelves.length]
  next.focus({ preventScroll: true })
  revealShelf(next, 'instant')
}

/**
 * The Library's shelves: All, a reading status each, the saved filters and Archived. They look like tabs
 * but are buttons that are pressed or not, since a shelf only filters the one list below.
 *
 * A saved filter's menu opens from the button behind its name while it is open, and with a right click,
 * a long press or the context menu key on any of them.
 */
export function LibraryShelves({
  ref,
  open,
  loading,
  counts,
  statuses,
  saved,
  changed,
  hasArchived,
  selecting,
  onOpen,
  onSaveNew,
  canSaveNew,
  ...actions
}: LibraryShelvesProps) {
  const { t } = useLingui()
  const label = useLabel()
  const phone = usePhoneWidth()
  const own = useRef<HTMLDivElement>(null)
  const row = ref ?? own
  const openKey = shelfKey(open)

  const drawn = useRef<string>(undefined)
  // The numbers of the saved filters come a moment later and push the shelves behind them along.
  const counted = counts?.saved !== undefined
  useLayoutEffect(() => {
    if (loading) return
    const shelf = row.current?.querySelector<HTMLElement>('[data-shelf][data-active]')
    if (shelf) revealShelf(shelf, drawn.current && drawn.current !== openKey ? scrollBehavior() : 'instant')
    drawn.current = openKey
  }, [openKey, loading, counted, row])

  if (loading) {
    return (
      <div className="library-shelves" aria-hidden>
        <div className="library-shelves-loading">
          {['3rem', '6rem', '5rem', '6rem'].map((w, i) => (
            <Skeleton key={i} w={w} h="0.875rem" />
          ))}
        </div>
      </div>
    )
  }
  if (statuses.length === 0 && saved.length === 0 && !hasArchived) return null

  const inArchive = open.kind === 'archived'
  // The actions of a selection are others in Archived, so it can't be taken across.
  const blocked = (to: Shelf) => selecting && (to.kind === 'archived') !== inArchive
  const shelf = (to: Shelf, name: ReactNode, count: number | undefined, tip?: string) => {
    const key = shelfKey(to)
    const off = blocked(to)
    return (
      <Tooltip label={off ? t`Finish selecting first` : tip}>
        <button
          type="button"
          className="series-tab"
          data-shelf={key}
          data-active={key === openKey || undefined}
          aria-pressed={key === openKey}
          aria-disabled={off || undefined}
          tabIndex={key === openKey ? 0 : -1}
          onClick={() => !off && onOpen(to)}
        >
          {name}
          {counts && count !== undefined && <span className="library-shelf-count tnum">{formatNumber(count)}</span>}
        </button>
      </Tooltip>
    )
  }
  /** Every shelf in one sheet, in the order of the row, for a phone where most of them lie past the edge. */
  const inSheet = (to: Shelf, name: ReactNode, count: number | undefined, icon?: ReactNode) => (
    <Menu.RadioItem
      key={shelfKey(to)}
      value={shelfKey(to)}
      closeMenuOnClick
      disabled={blocked(to)}
      onClick={() => shelfKey(to) !== openKey && onOpen(to)}
    >
      <span className="library-shelves-choice">
        {icon}
        <span className="library-shelves-choice-name">{name}</span>
        {counts && count !== undefined && <span className="library-shelf-count tnum">{formatNumber(count)}</span>}
      </span>
    </Menu.RadioItem>
  )
  const allShelves = (
    <Menu sheetTitle={t`All shelves`} withinPortal>
      <Menu.Target>
        <ActionIcon className="library-shelves-all" variant="subtle" color="var(--neutral)" size={44} aria-label={t`All shelves`}>
          <IconListDetails size={20} />
        </ActionIcon>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.RadioGroup value={openKey}>
          {inSheet(ALL, t`All`, counts?.all)}
          {statuses.map((status) =>
            inSheet({ kind: 'status', status }, label(readingStatusVisual(status).label), counts?.statuses.get(status) ?? 0),
          )}
          {saved.length > 0 && <Menu.Label>{t`Saved filters`}</Menu.Label>}
          {saved.map((filter) =>
            inSheet({ kind: 'saved', id: filter.id }, filter.name, counts?.saved?.get(filter.id), <IconBookmark size={16} aria-hidden />),
          )}
          {hasArchived && <Menu.Divider />}
          {hasArchived &&
            inSheet(
              { kind: 'archived' },
              t({ message: 'Archived', context: 'series' }),
              counts?.archived,
              <IconArchive size={16} aria-hidden />,
            )}
        </Menu.RadioGroup>
      </Menu.Dropdown>
    </Menu>
  )
  const archivedShelf = hasArchived && (
    <span className="library-shelf library-shelf-archived">
      {shelf(
        { kind: 'archived' },
        <>
          <IconArchive size={16} aria-hidden />
          {t({ message: 'Archived', context: 'series' })}
        </>,
        counts?.archived,
      )}
    </span>
  )

  return (
    <div ref={row} className="library-shelves" role="group" aria-label={t`Library view`} onKeyDown={onKeyDown}>
      <div className="series-tabs library-shelves-scroll">
        {/* One child, so lib/scrollFades.ts sees the row grow when a shelf joins it. */}
        <div className="library-shelves-row">
          <span className="library-shelf">{shelf(ALL, t`All`, counts?.all)}</span>
          {statuses.map((status) => (
            <span key={status} className="library-shelf">
              {shelf({ kind: 'status', status }, label(readingStatusVisual(status).label), counts?.statuses.get(status) ?? 0)}
            </span>
          ))}
          {(saved.length > 0 || onSaveNew) && <span className="library-shelves-divider" aria-hidden />}
          {saved.map((filter, index) => (
            <SavedShelf
              key={filter.id}
              filter={filter}
              first={index === 0}
              last={index === saved.length - 1}
              open={open.kind === 'saved' && open.id === filter.id}
              changed={changed}
              draw={(name, tip) => shelf({ kind: 'saved', id: filter.id }, name, counts?.saved?.get(filter.id), tip)}
              {...actions}
            />
          ))}
          {onSaveNew && (
            <Tooltip label={canSaveNew ? t`Save these filters as a shelf` : t`Set a filter first`}>
              <ActionIcon
                className="library-shelf-add"
                variant="subtle"
                color="var(--neutral)"
                size={28}
                aria-label={t`Save these filters as a shelf`}
                aria-disabled={!canSaveNew || undefined}
                onClick={() => canSaveNew && onSaveNew()}
              >
                <IconPlus size={16} />
              </ActionIcon>
            </Tooltip>
          )}
          {phone && archivedShelf}
        </div>
      </div>
      {phone ? allShelves : archivedShelf}
    </div>
  )
}

function SavedShelf({
  filter,
  first,
  last,
  open,
  changed,
  draw,
  ...actions
}: {
  filter: SavedFilterDto
  first: boolean
  last: boolean
  open: boolean
  changed: boolean
  draw: (name: ReactNode, tip: string | undefined) => ReactNode
} & SavedShelfActions) {
  const { t } = useLingui()
  const { name } = filter
  const label = useRef<HTMLSpanElement>(null)
  const [cut, setCut] = useState(false)
  useLayoutEffect(() => {
    const el = label.current
    if (el) setCut(el.scrollWidth > el.clientWidth)
  }, [name])
  const edited = open && changed

  const items = (
    <>
      {edited && (
        <>
          <Menu.Item leftSection={<IconDeviceFloppy size={16} />} onClick={() => actions.onSaveChanges(filter)}>
            <Trans>Save changes to {name}</Trans>
          </Menu.Item>
          <Menu.Item leftSection={<IconArrowBackUp size={16} />} onClick={() => actions.onRevert(filter)}>
            <Trans>Go back to {name}</Trans>
          </Menu.Item>
          <Menu.Divider />
        </>
      )}
      <Menu.Item leftSection={<IconPencil size={16} />} onClick={() => actions.onRename(filter)}>
        <Trans>Rename</Trans>
      </Menu.Item>
      <Menu.Item leftSection={<IconStar size={16} />} onClick={() => actions.onToggleDefault(filter)}>
        {filter.isDefault ? <Trans>Stop opening the Library with this</Trans> : <Trans>Open the Library with this</Trans>}
      </Menu.Item>
      <Menu.Item leftSection={<IconChevronLeft size={16} />} disabled={first} onClick={() => actions.onMove(filter, -1)}>
        <Trans>Move earlier</Trans>
      </Menu.Item>
      <Menu.Item leftSection={<IconChevronRight size={16} />} disabled={last} onClick={() => actions.onMove(filter, 1)}>
        <Trans>Move later</Trans>
      </Menu.Item>
      <Menu.Divider />
      <Menu.Item color="var(--danger)" leftSection={<IconTrash size={16} />} onClick={() => actions.onDelete(filter)}>
        <Trans>Delete</Trans>
      </Menu.Item>
    </>
  )

  return (
    <span className="library-shelf" data-saved>
      <Menu position="bottom-start" withinPortal sheetTitle={name}>
        <Menu.ContextMenu>
          {draw(
            <>
              <IconBookmark size={16} aria-hidden />
              {filter.isDefault && <IconStar size={13} aria-label={t`Opens by default`} />}
              <span ref={label} className="library-shelf-name">
                {name}
              </span>
              {edited && (
                <span className="library-shelf-dot">
                  <VisuallyHidden>
                    <Trans>Unsaved changes</Trans>
                  </VisuallyHidden>
                </span>
              )}
            </>,
            cut ? name : undefined,
          )}
        </Menu.ContextMenu>
        <Menu.Dropdown aria-label={t`Options for ${name}`}>{items}</Menu.Dropdown>
      </Menu>
      {open && (
        <Menu position="bottom-end" withinPortal sheetTitle={name}>
          <Menu.Target>
            <OverflowButton size={28} className="library-shelf-more" aria-label={t`Options for ${name}`} />
          </Menu.Target>
          <Menu.Dropdown>{items}</Menu.Dropdown>
        </Menu>
      )}
    </span>
  )
}
