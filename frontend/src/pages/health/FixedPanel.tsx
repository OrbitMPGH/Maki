import { Button, Stack } from '@mantine/core'
import { Link } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useHealthData, type HealthFixed } from '../../api/health'
import { ListError } from '../../components/ui/ListState'
import { Panel } from '../../components/ui/Panel'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { TimeAgo } from '../../components/ui/TimeAgo'
import { IconCircleCheck, IconHistory } from '../../lib/icons'

/** The last few problems that went away. Not there when there are none. */
export function FixedPanel({ active }: { active: boolean }) {
  const { t } = useLingui()
  const fixed = useHealthData<HealthFixed[]>('/fixed', active, 60_000)
  const failed = fixed.isError && !fixed.data
  if (!failed && !fixed.data?.length) return null

  return (
    <Stack gap="sm">
      <SectionHeader
        icon={IconHistory}
        title={t`Fixed lately`}
        action={
          <Button component={Link} to="/health?tab=history" size="compact-sm" variant="subtle" color="var(--ink-3)">
            <Trans>History</Trans>
          </Button>
        }
      />
      {failed ? (
        <ListError
          title={t`Couldn't load what was fixed`}
          error={fixed.error}
          onRetry={fixed.refetch}
          retrying={fixed.isFetching}
        />
      ) : (
        <Panel p={0} className="health-lines">
          {fixed.data?.map((row) => (
            <div key={row.id}>
              <IconCircleCheck size={16} color="var(--ok)" aria-hidden />
              <span>{row.message}</span>
              <TimeAgo value={row.at} className="health-line-end tnum" />
            </div>
          ))}
        </Panel>
      )}
    </Stack>
  )
}
