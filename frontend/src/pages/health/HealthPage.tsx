import { Button, Group, Stack, Tabs, Text } from '@mantine/core'
import { startTransition, useEffect, useRef, useState, type ReactNode } from 'react'
import { useSearchParams } from 'react-router-dom'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { plural } from '@lingui/core/macro'
import { Menu } from '../../components/ui/Menu'
import '../../styles/health.css'
import { useTabNear, useTabPress } from '../../lib/tabStage'
import { IconRefresh, IconScan, IconSettings } from '../../lib/icons'
import { useHealthAction, useHealthData, type HealthOverview, type OperationGroup as OperationGroupData } from '../../api/health'
import { PageBar, PageBarSearch } from '../../components/ui/PageBar'
import { HeaderActionButton, PageHeader, type HeaderAction } from '../../components/ui/PageHeader'
import { Panel } from '../../components/ui/Panel'
import { TabStage } from '../../components/ui/TabStage'
import { Callout } from '../../components/ui/Callout'
import { Note } from '../../components/ui/Note'
import { StatusDot } from '../../components/ui/StatusDot'
import { useLabel } from '../../i18n-context'
import { formatNumber } from '../../format'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { readStored, writeStored } from '../../components/ui/viewPrefs'
import { goToOnPage } from '../../lib/pageScroll'
import type { DeletePlan } from '../../lib/healthPicks'
import { ProgressBar } from '../../components/ui/ProgressBar'
import { OverviewTab } from './OverviewTab'
import { RUNNING_STATES, STATUS_LABEL } from './shared'
import { useClampedPage } from './useClampedPage'
import { FilesTab } from './FilesTab'
import { useFilesTab } from './useFilesTab'
import { HistoryTab, type HistoryEntry } from './HistoryTab'
import { BulkDeleteModal } from './BulkDeleteModal'
import { RepairsTab } from './RepairsTab'
import { OperationReview } from './OperationReview'

/** The files of offline folders, held in one note: nobody can say they are gone, and every fix is refused. */
function OnHoldNote({ count, paths, action }: { count: number; paths: string[]; action?: ReactNode }) {
  const path = paths[0] ?? ''
  const list = paths.join(', ')
  return (
    <Callout
      tone="warn"
      mb="md"
      title={<Plural value={count} one="# file is on hold" other="# files are on hold" />}
      actions={action}
    >
      {paths.length > 1 ? (
        <Trans>
          These folders are offline, so Maki can't tell what is really gone: {list}. It looks again when they are back.
        </Trans>
      ) : (
        <Trans>{path} is offline, so Maki can't tell what is really gone. It looks again when the folder is back.</Trans>
      )}
    </Callout>
  )
}

const NOTE_KINDS = ['none', 'scan', 'hold'] as const

/**
 * The line under the tabs, on Overview under its first panel: what the last scan skipped, or on Files the
 * files an offline folder holds.
 * It arrives with the overview, after the page is drawn, so a visit that follows one with a note keeps
 * the note's room free until then.
 */
function HealthNotes({ overview, files }: { overview: HealthOverview | undefined; files: boolean }) {
  const refresh = useHealthAction()
  const key = files ? 'health-note-files' : 'health-note'
  const held = files ? (overview?.roots.filter((r) => r.offline && r.onHold > 0) ?? []) : []
  const text = overview?.scanNotes.join(' ')
  const stored = overview?.scanNoteStored
  const kind = held.length > 0 ? 'hold' : text || stored ? 'scan' : 'none'
  const shown = overview ? kind : readStored(key, NOTE_KINDS, 'none')
  useEffect(() => {
    if (overview) writeStored(key, kind)
  }, [overview, key, kind])

  if (shown === 'none') return null
  const button = (
    <Button
      size="xs"
      variant="default"
      leftSection={<IconRefresh size={16} />}
      loading={refresh.isPending}
      onClick={() => refresh.mutate({ path: '/refresh', body: {} })}
    >
      <Trans>Check again</Trans>
    </Button>
  )
  const note =
    shown === 'hold' ? (
      <OnHoldNote count={held.reduce((sum, r) => sum + r.onHold, 0)} paths={held.map((r) => r.path)} action={button} />
    ) : (
      <Note tone="warn" mb>
        {text || (stored ? <Trans>Last partial scan: {stored}</Trans> : '\u00a0')}
      </Note>
    )
  if (overview) return note
  return (
    <div aria-hidden inert style={{ visibility: 'hidden' }}>
      {note}
    </div>
  )
}

const NOTHING_TO_DELETE: DeletePlan = { files: [], spares: [], kept: 0 }

export default function HealthPage() {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const [params, setParams] = useSearchParams()
  const tab = params.get('tab') ?? 'overview'
  const [marked, press] = useTabPress(tab)
  const [near, nearTab] = useTabNear<'files' | 'repairs' | 'history'>()
  // Quick while a scan is in flight so its progress moves; otherwise only a slow check for scans
  // that started elsewhere.
  const overview = useHealthData<HealthOverview>('', true, (data) =>
    data?.scans.some((s) => RUNNING_STATES.includes(s.status)) ? 5000 : 30_000,
  )
  const scanning = overview.data?.scans.some((s) => RUNNING_STATES.includes(s.status)) ?? false
  const [operationId, setOperationId] = useState<number | null>(null)
  const [historyPage, setHistoryPage] = useState(1)
  const [repairPage, setRepairPage] = useState(1)

  const list = useFilesTab({ active: tab === 'files' || near === 'files', params, scanning })
  const { action, root, refilter, setSearch, setRoot, setKind, setFileCase, deleteTargets, setDeleteTargets, deleting } = list
  const operations = useHealthData<{ items: OperationGroupData[]; total: number }>(
    `/operations?page=${repairPage}`,
    tab === 'repairs' || near === 'repairs',
    (data) => (data?.items.some((g) => RUNNING_STATES.includes(g.status)) ? 5000 : false),
    true,
  )
  const history = useHealthData<{ items: HistoryEntry[]; total: number }>(
    `/history?page=${historyPage}`,
    tab === 'history' || near === 'history',
    false,
    true,
  )
  useClampedPage(repairPage, setRepairPage, operations.data?.total)
  useClampedPage(historyPage, setHistoryPage, history.data?.total)

  // Separate instances so one control's pending state does not spin the others.
  const refresh = useHealthAction()
  const quick = useHealthAction()
  const run = (path: string, body = {}) => quick.mutate({ path, body })
  const scanRoot = tab === 'files' && root ? Number(root) : null
  const scanRootPath = scanRoot ? overview.data?.roots.find((r) => r.id === scanRoot)?.path : undefined
  const setAddress = (changes: Record<string, string>, replace = false) =>
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev)
        for (const [key, value] of Object.entries(changes)) next.set(key, value)
        // The kind a link named goes with the Files tab, so that following the link again starts afresh.
        if (next.get('tab') !== 'files') next.delete('kind')
        return next
      },
      { replace },
    )
  const openTab = (value: string) => press(value, () => setAddress({ tab: value }))
  // A cell of the Overview leads to a place on this page, which may first have to open its tab.
  const checksRef = useRef<HTMLDivElement>(null)
  const filesRef = useRef<HTMLDivElement>(null)
  const goingTo = useRef<string | null>(null)
  const goToTab = (next: 'overview' | 'files') => {
    const target = next === 'files' ? filesRef : checksRef
    if (tab === next && target.current) goToOnPage(target.current)
    else goingTo.current = next
  }
  const onTabShown = (shown: string) => {
    const target = shown === 'files' ? filesRef : checksRef
    if (goingTo.current === shown && target.current) goToOnPage(target.current)
    goingTo.current = null
  }
  const showOpenFiles = () => {
    goToTab('files')
    // Together with the address, which the router changes in a transition too.
    startTransition(() =>
      refilter(() => {
        setSearch('')
        setRoot(null)
        setKind(null)
        setFileCase(null)
      }),
    )
    setAddress({ tab: 'files', state: 'open' }, tab === 'files')
  }
  // The Overview says itself what it could not load, with a Retry.
  const overviewError = tab === 'overview' && !overview.data ? null : overview.error
  const queryError = overviewError ?? operations.error ?? history.error
  const error = queryError ?? action.error ?? quick.error ?? refresh.error
  const { openFiles = 0 } = overview.data ?? {}
  const tabRow = useRef<HTMLDivElement>(null)
  const checkNow = () => refresh.mutate({ path: '/refresh', body: {} })
  const scanAction: HeaderAction = {
    id: 'scan',
    label: t`Scan files`,
    icon: IconScan,
    primary: true,
    variant: 'default',
    phone: 'button',
    menuWidth: 320,
    menu: (
      <>
        {scanRootPath && (
          <Menu.Label>
            <Trans>Only {scanRootPath}, the root chosen on the Files tab</Trans>
          </Menu.Label>
        )}
        <Menu.Item onClick={() => run('/scans', { rootFolderId: scanRoot })}>
          <Text size="sm" fw={600}>
            <Trans>Index</Trans>
          </Text>
          <Text size="xs" c="var(--ink-4)">
            <Trans>Finds missing, new or broken files. Takes seconds.</Trans>
          </Text>
        </Menu.Item>
        <Menu.Item onClick={() => run('/scans', { rootFolderId: scanRoot, verify: true })}>
          <Text size="sm" fw={600}>
            <Trans>Verify</Trans>
          </Text>
          <Text size="xs" c="var(--ink-4)">
            <Trans>Reads every byte to catch rotted files. About half an hour per 100 GB.</Trans>
          </Text>
        </Menu.Item>
      </>
    ),
  }

  return (
    <SurfaceFrame pageStyle="operational" className="health-surface" data-page-bar="wide">
      <PageBar
        title={t`Health`}
        tabs={[
          { value: 'overview', label: t`Overview` },
          { value: 'files', label: t`Files`, count: openFiles || undefined },
          { value: 'repairs', label: t`Repairs` },
          { value: 'history', label: t`History` },
        ]}
        value={marked}
        onChange={openTab}
        watch={tabRow}
        actions={
          <>
            <PageBarSearch />
            <HeaderActionButton action={scanAction} size="xs" />
          </>
        }
      />
      <PageHeader
        compact
        title={t`Health`}
        items={[
          {
            id: 'check',
            label: t`Check now`,
            icon: IconRefresh,
            phone: 'icon',
            loading: refresh.isPending,
            onClick: checkNow,
          },
          {
            id: 'settings',
            label: t`Health settings`,
            icon: IconSettings,
            to: '/settings?tab=system&s=health',
            wide: 'icon',
          },
          scanAction,
        ]}
      />

      {error && (
        <Note
          tone="danger"
          role="alert"
          mb
          closeLabel={queryError ? undefined : t`Dismiss`}
          onClose={() => {
            action.reset()
            quick.reset()
            refresh.reset()
          }}
        >
          {error.message}
        </Note>
      )}
      {overview.data?.scans
        .filter((s) => ['pending', 'running'].includes(s.status))
        .map((scan) => {
          const { id: scanId, completed, total } = scan
          const scanStatus = renderLabel(STATUS_LABEL[scan.status] ?? scan.status)
          const scanTitle = scan.verify
            ? t`Verify scan ${scanId}: ${scanStatus}`
            : t`Index scan ${scanId}: ${scanStatus}`
          const indeterminate = scan.status === 'pending' || total <= 0
          return (
            <Panel key={scan.id} p="sm" mb="lg">
              <Stack gap="xs">
                <Group justify="space-between" wrap="nowrap" gap="md">
                  <Group gap="sm" wrap="wrap" style={{ minWidth: 0 }}>
                    <StatusDot tone="info" live>
                      {scanTitle}
                    </StatusDot>
                    <Text size="sm" c="var(--ink-3)" className="tnum">
                      {plural(total, {
                        one: `${completed} / # file inspected`,
                        other: `${completed} / # files inspected`,
                      })}
                    </Text>
                  </Group>
                  <Button size="xs" variant="default" onClick={() => run(`/scans/${scan.id}/cancel`)}>
                    <Trans>Cancel scan</Trans>
                  </Button>
                </Group>
                <ProgressBar
                  kind="working"
                  value={indeterminate ? null : completed}
                  max={total}
                  moving={scan.status === 'running'}
                  label={indeterminate ? scanTitle : undefined}
                />
              </Stack>
            </Panel>
          )
        })}
      <Tabs
        value={marked}
        onChange={(value) => openTab(value ?? 'overview')}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <Tabs.List ref={tabRow}>
          <Tabs.Tab value="overview">
            <Trans>Overview</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="files" {...nearTab('files')}>
            <Trans>Files</Trans>
            {openFiles > 0 && <span className="series-tab-count tnum">{formatNumber(openFiles)}</span>}
          </Tabs.Tab>
          <Tabs.Tab value="repairs" {...nearTab('repairs')}>
            <Trans>Repairs</Trans>
          </Tabs.Tab>
          <Tabs.Tab value="history" {...nearTab('history')}>
            <Trans>History</Trans>
          </Tabs.Tab>
        </Tabs.List>
        <TabStage panel keep value={tab} onShown={onTabShown}>
          {tab === 'overview' ? (
            <OverviewTab
              checksRef={checksRef}
              overview={overview}
              run={run}
              refresh={{ run: checkNow, pending: refresh.isPending }}
              notes={<HealthNotes overview={overview.data} files={false} />}
              showChecks={() => goToTab('overview')}
              showOpenFiles={showOpenFiles}
            />
          ) : (
            <>
              <HealthNotes overview={overview.data} files={tab === 'files'} />
              {tab === 'files' ? (
                <FilesTab top={filesRef} list={list} overview={overview} setAddress={setAddress} />
              ) : tab === 'repairs' ? (
                <RepairsTab operations={operations} page={repairPage} setPage={setRepairPage} onReview={setOperationId} />
              ) : (
                tab === 'history' && <HistoryTab history={history} page={historyPage} setPage={setHistoryPage} />
              )}
            </>
          )}
        </TabStage>
      </Tabs>

      {operationId != null && (
        <OperationReview key={operationId} id={operationId} close={() => setOperationId(null)} open={setOperationId} />
      )}

      <BulkDeleteModal
        // A fresh dialog per batch, so a confirmation ticked for one never carries over to the next.
        key={deleteTargets ? [...deleteTargets.files, ...deleteTargets.spares].map((f) => f.id).join(',') : 'closed'}
        opened={deleteTargets != null}
        close={() => setDeleteTargets(null)}
        plan={deleteTargets ?? NOTHING_TO_DELETE}
        pending={deleting}
        onConfirm={() => {
          if (deleteTargets) void list.deleteFiles(deleteTargets)
        }}
      />
    </SurfaceFrame>
  )
}
