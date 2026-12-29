import { useState, type ReactNode } from 'react'
import { ActionIcon, Divider, Popover, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import {
  IconBooks,
  IconChevronDown,
  IconChevronRight,
  IconColumns,
  IconLayoutGrid,
  IconSortAscendingNumbers,
} from '../../lib/icons'
import { DrillMultiChoices, DrillSwitch } from '../ui/DrillControls'
import { DrillPanes } from '../ui/DrillPanes'
import { DrillBack, DrillChoices, DrillRow, useDrillPages } from '../ui/DrillPanel'
import { HIDABLE_CHAPTER_COLUMNS, type HidableChapterColumn } from './chapterTable'

type SortKey = 'number' | 'released'
type ShowAs = 'list' | 'shelf'

interface ChapterViewMenuProps {
  /** Left out for a series mostly without volumes. The shelf has no columns, no groups and nothing to fold. */
  showAs?: { value: ShowAs; onChange: (value: ShowAs) => void }
  order: {
    key: SortKey
    onKey: (key: SortKey) => void
    descending: boolean
    onDescending: (descending: boolean) => void
  }
  grouping: {
    checked: boolean
    /** Why grouping can't apply right now, or null while it can. */
    blockedBy: 'release' | 'none' | null
    onChange: (on: boolean) => void
    /** The table is grouped at this moment. */
    active: boolean
    onCollapseAll: () => void
    onExpandAll: () => void
  }
  hidden: ReadonlySet<HidableChapterColumn>
  onToggleColumn: (column: HidableChapterColumn) => void
  /** Not there when reading isn't tracked, since no volume is ever finished then. */
  foldFinished?: { checked: boolean; onChange: (on: boolean) => void }
  hideUnwanted: { checked: boolean; onChange: (on: boolean) => void }
}

type ViewPage = 'main' | 'showAs' | 'order' | 'group' | 'columns'

const VIEW_PARENTS: Record<ViewPage, ViewPage> = { main: 'main', showAs: 'main', order: 'main', group: 'main', columns: 'main' }

const Note = ({ children }: { children: ReactNode }) => (
  <Text size="xs" c="var(--ink-3)" px={10} pb={6}>
    {children}
  </Text>
)

/** How the chapter list is drawn: rows that each say their present value and open its choices, and two switches. */
export function ChapterViewMenu({ showAs, order, grouping, hidden, onToggleColumn, foldFinished, hideUnwanted }: ChapterViewMenuProps) {
  const { t } = useLingui()
  const [open, setOpen] = useState(false)
  const pages = useDrillPages<ViewPage>('main', VIEW_PARENTS)
  const columnLabels: Record<HidableChapterColumn, string> = {
    title: t`Title`,
    released: t`Released`,
    source: t`Source`,
    status: t`Status`,
  }
  const allColumns = HIDABLE_CHAPTER_COLUMNS.length
  const shown = HIDABLE_CHAPTER_COLUMNS.filter((column) => !hidden.has(column))
  const shownColumns = shown.length
  const pick = <T,>(change: (value: T) => void) => (value: T) => {
    change(value)
    pages.back()
  }
  const onOff = (on: boolean) => (on ? t`On` : t`Off`)
  const shelf = showAs?.value === 'shelf'
  const directions = [
    { value: 'asc', label: order.key === 'released' && !shelf ? t`Oldest release first` : t`Oldest first` },
    { value: 'desc', label: order.key === 'released' && !shelf ? t`Newest release first` : t`Newest first` },
  ]

  return (
    <Popover
      opened={open}
      onChange={setOpen}
      position="bottom-end"
      width={320}
      shadow="md"
      withinPortal
      trapFocus
      returnFocus
      closeOnEscape={false}
    >
      <Popover.Target>
        <ActionIcon
          size="input-sm"
          variant={open ? 'light' : 'default'}
          aria-label={t`View`}
          data-tip={t`View`}
          onClick={() => {
            pages.reset()
            setOpen(!open)
          }}
        >
          <IconColumns size={16} />
        </ActionIcon>
      </Popover.Target>
      <Popover.Dropdown
        p={6}
        maw="calc(100vw - 2rem)"
        aria-label={t`View`}
        onKeyDown={(event) => {
          if (event.key !== 'Escape') return
          event.stopPropagation()
          if (pages.page === 'main') setOpen(false)
          else pages.back()
        }}
      >
        <DrillPanes page={pages.page} depth={pages.depth} bleed={6}>
          {pages.page === 'main' && (
            <>
              {showAs && (
                <DrillRow
                  ref={pages.rowRef('showAs')}
                  icon={IconLayoutGrid}
                  label={<Trans>Show as</Trans>}
                  value={showAs.value === 'shelf' ? t`Shelf` : t`List`}
                  onClick={() => pages.open('showAs')}
                />
              )}
              <DrillRow
                ref={pages.rowRef('order')}
                icon={IconSortAscendingNumbers}
                label={<Trans>Order</Trans>}
                value={shelf ? directions[order.descending ? 1 : 0].label : order.key === 'released' ? t`Release date` : t`Chapter number`}
                onClick={() => pages.open('order')}
              />
              {!shelf && (
                <>
                  <DrillRow
                    ref={pages.rowRef('group')}
                    icon={IconBooks}
                    label={<Trans>Group by volume</Trans>}
                    value={onOff(grouping.checked && grouping.blockedBy === null)}
                    disabled={grouping.blockedBy !== null}
                    onClick={() => pages.open('group')}
                  />
                  {grouping.blockedBy === 'release' && (
                    <Note>
                      <Trans>Volumes follow chapter order, so grouping is off while sorting by release date.</Trans>
                    </Note>
                  )}
                  {grouping.blockedBy === 'none' && (
                    <Note>
                      <Trans>No chapter in this series has a volume number.</Trans>
                    </Note>
                  )}
                  <DrillRow
                    ref={pages.rowRef('columns')}
                    icon={IconColumns}
                    label={<Trans>Columns</Trans>}
                    value={shownColumns === allColumns ? t`All ${allColumns}` : t`${shownColumns} of ${allColumns}`}
                    onClick={() => pages.open('columns')}
                  />
                </>
              )}
              <Divider my={6} color="var(--hairline)" />
              {foldFinished && !shelf && (
                <DrillSwitch
                  size="sm"
                  label={<Trans>Fold finished volumes</Trans>}
                  hint={grouping.active ? undefined : <Trans>Works while the list is grouped by volume.</Trans>}
                  checked={foldFinished.checked}
                  onChange={foldFinished.onChange}
                />
              )}
              <DrillSwitch
                size="sm"
                label={<Trans>Hide chapters you don't want</Trans>}
                hint={<Trans>Those with Wanted off and no file.</Trans>}
                checked={hideUnwanted.checked}
                onChange={hideUnwanted.onChange}
              />
            </>
          )}
          {pages.page === 'showAs' && showAs && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>Show as</Trans>} onBack={pages.back} />
              <DrillChoices
                label={t`Show as`}
                value={showAs.value}
                options={[
                  { value: 'list', label: t`List` },
                  { value: 'shelf', label: t`Shelf` },
                ]}
                onPick={pick((value) => showAs.onChange(value as ShowAs))}
              />
            </>
          )}
          {pages.page === 'order' && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>Order</Trans>} onBack={pages.back} />
              {!shelf && (
                <>
                  <DrillChoices
                    label={t`Order`}
                    value={order.key}
                    options={[
                      { value: 'number', label: t`Chapter number` },
                      { value: 'released', label: t`Release date` },
                    ]}
                    onPick={(value) => order.onKey(value as SortKey)}
                  />
                  <Divider my={6} color="var(--hairline)" />
                </>
              )}
              <DrillChoices
                label={t`Direction`}
                value={order.descending ? 'desc' : 'asc'}
                options={directions}
                onPick={(value) => order.onDescending(value === 'desc')}
              />
            </>
          )}
          {pages.page === 'group' && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>Group by volume</Trans>} onBack={pages.back} />
              <DrillChoices
                label={t`Group by volume`}
                value={grouping.checked ? 'on' : 'off'}
                options={[
                  { value: 'on', label: t`On` },
                  { value: 'off', label: t`Off` },
                ]}
                onPick={pick((value) => grouping.onChange(value === 'on'))}
              />
              {grouping.active && (
                <>
                  <Divider my={6} color="var(--hairline)" />
                  <DrillRow icon={IconChevronRight} label={<Trans>Collapse all</Trans>} chevron={false} onClick={grouping.onCollapseAll} />
                  <DrillRow icon={IconChevronDown} label={<Trans>Expand all</Trans>} chevron={false} onClick={grouping.onExpandAll} />
                </>
              )}
            </>
          )}
          {pages.page === 'columns' && (
            <>
              <DrillBack ref={pages.backRef} title={<Trans>Columns</Trans>} onBack={pages.back} />
              <DrillMultiChoices
                label={t`Columns`}
                value={shown}
                options={HIDABLE_CHAPTER_COLUMNS.map((column) => ({ value: column, label: columnLabels[column] }))}
                onChange={(next) => {
                  const changed = HIDABLE_CHAPTER_COLUMNS.find((column) => next.includes(column) === hidden.has(column))
                  if (changed) onToggleColumn(changed)
                }}
              />
            </>
          )}
        </DrillPanes>
      </Popover.Dropdown>
    </Popover>
  )
}
