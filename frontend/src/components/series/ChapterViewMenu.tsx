import { Hint, DefBtn } from '@/components/ui/Text'
import { ActionIcon, Checkbox, Group, Popover, Radio, Stack, Switch, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { IconColumns } from '@/lib/icons'
import { HIDABLE_CHAPTER_COLUMNS, type HidableChapterColumn } from './chapterTable'

type SortKey = 'number' | 'released'
type GroupingControl =  {
  checked: boolean; blockedBy: 'release' | 'none' | null; onChange: (on: boolean) => void; active: boolean; onCollapseAll: () => void;
  onExpandAll: () => void;
}
type ChapterViewMenuProps =  {
  sortKey: SortKey; onSortKey: (key: SortKey) => void; hidden: ReadonlySet<HidableChapterColumn>;
  onToggleColumn: (column: HidableChapterColumn) => void; grouping: GroupingControl;
}

export function ChapterViewMenu({ sortKey, onSortKey, hidden, onToggleColumn, grouping }: ChapterViewMenuProps) {
  const { t } = useLingui()
  const columnLabels: Record<HidableChapterColumn, string> = { title: t`Title`, released: t`Released`, source: t`Source`, status: t`Status`, }
  const { blockedBy } = grouping
  return (
    <Popover position="bottom-end" shadow="md" withinPortal trapFocus returnFocus>
      <Popover.Target>
        <ActionIcon size="input-xs" variant="default" aria-label={t`Sort and columns`} data-tip={t`Sort and columns`}><IconColumns /></ActionIcon>
      </Popover.Target>
      <Popover.Dropdown p="sm" maw="min(280px, calc(100vw - 2rem))">
        <Stack gap="md">
          <Radio.Group label={<Trans>Sort by</Trans>} value={sortKey} onChange={(v) => onSortKey(v === 'released' ? 'released' : 'number')}>
            <Stack gap={6} mt={6}>
              <Radio size="xs" value="number" label={<Trans>Chapter number</Trans>} />
              <Radio size="xs" value="released" label={<Trans>Release date</Trans>} />
            </Stack>
          </Radio.Group>
          <Stack gap={6}>
            <Switch
              size="xs" label={<Trans>Group by volume</Trans>} checked={grouping.checked} disabled={blockedBy !== null} onChange={(e) => grouping.onChange(e.currentTarget.checked)}
            />
            {blockedBy === 'release' && (<Hint><Trans>Volumes follow chapter order, so grouping is off while sorting by release date.</Trans></Hint>)}
            {blockedBy === 'none' && (<Hint><Trans>No chapter in this series has a volume number.</Trans></Hint>)}
            {grouping.active && (
              <Group gap="xs">
                <DefBtn size="compact-xs" onClick={grouping.onCollapseAll}><Trans>Collapse all</Trans></DefBtn>
                <DefBtn size="compact-xs" onClick={grouping.onExpandAll}><Trans>Expand all</Trans></DefBtn>
              </Group>
            )}
          </Stack>
          <div role="group" aria-labelledby="chapter-columns-label">
            <Text id="chapter-columns-label" size="sm" fw={500}><Trans>Columns</Trans></Text>
            <Stack gap={6} mt={6}>
              {HIDABLE_CHAPTER_COLUMNS.map((col) => (<Checkbox key={col} size="xs" label={columnLabels[col]} checked={!hidden.has(col)} onChange={() => onToggleColumn(col)} />))}
            </Stack>
          </div>
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}
