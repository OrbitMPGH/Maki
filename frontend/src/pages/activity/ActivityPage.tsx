import { useRef } from 'react'
import { Group, Tabs } from '@mantine/core'
import { useSearchParams } from 'react-router-dom'
import { Trans, useLingui } from '@lingui/react/macro'
import { useTabSwitched } from '../../lib/useTabSwitch'
import { usePhoneWidth } from '../../lib/phoneWidth'
import { useQueuePause } from '../../api/hooks'
import { useAuth } from '../../auth/AuthProvider'
import { QueueActions } from '../../components/QueueActions'
import { QueuePauseButton, QueuePauseState } from '../../components/QueuePause'
import { PageBar, PageBarSearch } from '../../components/ui/PageBar'
import { PageHeader } from '../../components/ui/PageHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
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

  // URL-synced like SeriesDetailPage's chapters/files/details tabs, so a link to Activity can point
  // straight at Upgrades and a refresh doesn't bounce back to Queue.
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedTab = searchParams.get('tab')
  const tab: ActivityTab =
    requestedTab === 'history' || requestedTab === 'upgrades' || requestedTab === 'upcoming' ? requestedTab : 'queue'
  const changeTab = (value: string | null) => {
    if (!value) return
    const next = new URLSearchParams(searchParams)
    if (value === 'queue') next.delete('tab')
    else next.set('tab', value)
    setSearchParams(next, { replace: true })
  }

  const revert = useRevertUpgrades()
  const history = useHistoryList(tab)
  const upgrades = useUpgradesTab(tab)
  const { pendingProposals } = upgrades
  const list = useQueueTab(tab)
  const { clearable, setClearConfirmOpen } = list
  const tabSwitched = useTabSwitched(tab)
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
        value={tab}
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
        value={tab}
        variant="unstyled"
        className="tab-stage"
        data-tab-switched={tabSwitched || undefined}
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
        onChange={changeTab}
        keepMounted={false}
      >
        <Tabs.List ref={tabRow}>
          <Tabs.Tab value="queue"><Trans>Queue</Trans></Tabs.Tab>
          <Tabs.Tab value="history"><Trans>History</Trans></Tabs.Tab>
          <Tabs.Tab value="upgrades">
            <Trans>Upgrades</Trans>
            {pendingProposals > 0 && <span className="series-tab-count tnum">{pendingProposals}</span>}
          </Tabs.Tab>
          <Tabs.Tab value="upcoming"><Trans>Upcoming</Trans></Tabs.Tab>
        </Tabs.List>

        <Tabs.Panel value="upcoming">
          <UpcomingView />
        </Tabs.Panel>

        <Tabs.Panel value="queue">
          <QueueTab list={list} queuePause={queuePause} onTab={changeTab} />
        </Tabs.Panel>

        <Tabs.Panel value="history">
          <HistoryTab list={history} revert={revert} />
        </Tabs.Panel>

        <Tabs.Panel value="upgrades">
          <UpgradesTab list={upgrades} revert={revert} />
        </Tabs.Panel>
      </Tabs>
    </SurfaceFrame>
  )
}
