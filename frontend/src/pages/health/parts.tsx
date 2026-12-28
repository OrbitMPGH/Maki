import { Pagination, Skeleton, Stack } from '@mantine/core'
import type { PaneAction } from '../../components/ui/DetailPane'
import { Menu } from '../../components/ui/Menu'
import { StatusDot } from '../../components/ui/StatusDot'
import { useLabel } from '../../i18n-context'
import { PAGE_SIZE, STATUS_LABEL, tone } from './shared'

/** A pager for one of the paged lists, shown above one page or while away from the first. */
export function ListPager({ page, onChange, total }: { page: number; onChange: (page: number) => void; total: number | undefined }) {
  if (total === undefined || (total <= PAGE_SIZE && page <= 1)) return null
  return <Pagination value={page} onChange={onChange} total={Math.max(page, Math.ceil(total / PAGE_SIZE))} />
}

export function Status({ value, hint }: { value: string; hint?: boolean }) {
  const renderLabel = useLabel()
  return (
    <StatusDot tone={hint ? 'info' : tone(value)} live={value === 'running'}>
      {renderLabel(STATUS_LABEL[value] ?? value)}
    </StatusDot>
  )
}

/** Holds the review dialogs' place while the file or operation loads. */
export function ReviewSkeleton() {
  return (
    <Stack gap="md" aria-hidden>
      <Skeleton h={14} w="50%" />
      <Skeleton h={10} w="80%" />
      <Skeleton h={120} />
    </Stack>
  )
}

/** An action in a menu. One that can't run now stays there and says why. */
export function MenuAction({ action }: { action: PaneAction }) {
  const { label, icon: ItemIcon, onRun, reason, danger } = action
  return (
    <Menu.Item
      leftSection={ItemIcon && <ItemIcon size={16} />}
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
