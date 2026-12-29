import { useRef } from 'react'
import { Group, Tabs } from '@mantine/core'
import { useSearchParams } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useTabNear, useTabPress } from '../../lib/tabStage'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useQueuePause } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { QueueActions } from '../../components/QueueActions'
import { QueuePauseButton, QueuePauseState } from '../../components/QueuePause'
import { PageBar, PageBarSearch } from '../../components/ui/PageBar'
import { PageHeader } from '../../components/ui/PageHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { TabStage } from '../../components/ui/TabStage'
import { UpcomingView } from '../../components/releases/UpcomingView'
import { HistoryTab } from './HistoryTab'
import { QueueTab } from './QueueTab'
import { useHistoryList } from './useHistoryList'
import { useUpgradesTab } from './useUpgradesTab'
import { useQueueTab } from './useQueueTab'
import type { ActivityTab } from './shared'
import { useRevertUpgrades } from './useRevertUpgrades'
import { UpgradesTab } from './UpgradesTab'

export default function ActivityPage() {
  const { t } = useLingui()
  const queuePause = useQueuePause().data
  const { can } = useAuth()
  const canManageQueue = can('ManageDownloadQueue')

  // URL-synced like the series page's chapters/files/details tabs, so a link to Activity can point
  // straight at Upgrades and a refresh doesn't bounce back to Queue.
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedTab = searchParams.get('tab')
  const tab: ActivityTab =
    requestedTab === 'history' || requestedTab === 'upgrades' || requestedTab === 'upcoming' ? requestedTab : 'queue'
  const [marked, press] = useTabPress(tab)
  const changeTab = (value: string | null) => {
    if (!value) return
    const next = new URLSearchParams(searchParams)
    if (value === 'queue') next.delete('tab')
    else next.set('tab', value)
    press(value, () => setSearchParams(next, { replace: true }))
  }
  const [near, nearTab] = useTabNear<ActivityTab>()

  const revert = useRevertUpgrades()
  const history = useHistoryList(tab === 'history' || near === 'history')
  const upgrades = useUpgradesTab(tab === 'upgrades' || near === 'upgrades')
  const { pendingProposals } = upgrades
  const list = useQueueTab(tab)
  const { clearable, setClearConfirmOpen } = list
  const tabRow = useRef<HTMLDivElement>(null)
  const phone = usePhoneWidth()

  return (
    <SurfaceFrame pageStyle="operational" data-page-bar="wide">
      <PageBar
        title={t`Activity`}
        tabs={[
          { value: 'queue', label: t`Queue` },
          { value: 'history', label: t`History` },
          { value: 'upgrades', label: t`Upgrades`, count: pendingProposals > 0 ? pendingProposals : undefined },
          { value: 'upcoming', label: t`Upcoming` },
        ]}
        value={marked}
        onChange={changeTab}
        watch={tabRow}
        meta={<QueuePauseState />}
        actions={
          <>
            <PageBarSearch />
            {canManageQueue && <QueuePauseButton size="xs" />}
          </>
        }
      />
      <PageHeader
        compact
        title={t`Activity`}
        actions={
          canManageQueue ? (
            <Group gap="xs" wrap="nowrap">
              <QueuePauseButton iconOnly={phone} />
              <QueueActions onClearQueue={clearable > 0 ? () => setClearConfirmOpen(true) : undefined} />
            </Group>
          ) : undefined
        }
      />

      <Tabs
        value={marked}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        onChange={changeTab}
      >
        <Tabs.List ref={tabRow}>
          <Tabs.Tab value="queue"><Trans>Queue</Trans></Tabs.Tab>
          <Tabs.Tab value="history" {...nearTab('history')}><Trans>History</Trans></Tabs.Tab>
          <Tabs.Tab value="upgrades" {...nearTab('upgrades')}>
            <Trans>Upgrades</Trans>
            {pendingProposals > 0 && <span className="series-tab-count tnum">{pendingProposals}</span>}
          </Tabs.Tab>
          <Tabs.Tab value="upcoming"><Trans>Upcoming</Trans></Tabs.Tab>
        </Tabs.List>

        <TabStage panel value={tab}>
          {tab === 'upcoming' ? (
            <UpcomingView />
          ) : tab === 'history' ? (
            <HistoryTab list={history} revert={revert} />
          ) : tab === 'upgrades' ? (
            <UpgradesTab list={upgrades} revert={revert} />
          ) : (
            <QueueTab list={list} queuePause={queuePause} onTab={changeTab} />
          )}
        </TabStage>
      </Tabs>
    </SurfaceFrame>
  )
}
