import { Group, Text } from '@mantine/core'
import { Trans } from '@lingui/react/macro'
import type { Achievement } from '../../api/hooks'
import { Panel } from '../../components/ui/Panel'
import { PanelTitle } from '../../components/ui/PanelTitle'
import { formatNumber } from '../../format'
import { IconTrophy } from '../../lib/icons'
import { AchievementGrid } from './AchievementGrid'

/** Every badge there is. `total` is how many, as the server counts them. */
export function BadgesPanel({ achievements, total: count }: { achievements: Achievement[]; total: number }) {
  const total = formatNumber(count)
  return (
    <Panel p="md">
      <Group justify="space-between" align="baseline" className="panel-title-row">
        <PanelTitle icon={IconTrophy}>
          <Trans>Badges</Trans>
        </PanelTitle>
        <Text size="sm" c="var(--ink-3)">
          <Trans>All {total}</Trans>
        </Text>
      </Group>
      <AchievementGrid achievements={achievements} />
    </Panel>
  )
}
