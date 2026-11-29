import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Group, Loader, Menu, Modal, SegmentedControl, Select, Text, TextInput, Tooltip, UnstyledButton } from '@mantine/core'
import { useDebouncedValue, useMediaQuery } from '@mantine/hooks'
import { useQuery } from '@tanstack/react-query'
import {
  IconArrowBarToDown,
  IconCopy,
  IconDownload,
  IconPlayerPause,
  IconPlayerPlay,
  IconSearch,
} from '../../lib/icons'
import {
  downloadLogs,
  fetchLiveLogs,
  fetchLogFile,
  useLogFiles,
  type LogEntry,
  type LogLevelCode,
  type LogQuery,
} from '../../api/logs'
import { ModalHeading } from '../ui/ModalShell'
import { MODAL_SIZE } from '../ui/modalSizes'
import { EmptyState } from '../ui/EmptyState'
import { copyText } from '../../lib/clipboard'
import { notifications } from '../../lib/toast'
import { formatBytes, formatDate, formatNumber, formatTimeWithSeconds } from '../../format'

const LIVE = 'live'
const POLL_MS = 2000
/** The most live lines kept on screen; older ones drop off the top as new ones arrive. */
const LIVE_KEEP = 3000

type MinLevel = 'all' | 'INF' | 'WRN' | 'ERR'

function useLevelNames(): Record<LogLevelCode, string> {
  const { t } = useLingui()
  return {
    VRB: t({ message: 'Verbose', context: 'log level' }),
    DBG: t({ message: 'Debug', context: 'log level' }),
    INF: t({ message: 'Information', context: 'log level' }),
    WRN: t({ message: 'Warning', context: 'log level' }),
    ERR: t({ message: 'Error', context: 'log level' }),
    FTL: t({ message: 'Fatal', context: 'log level' }),
  }
}

export function LogViewerModal({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  const phone = useMediaQuery('(max-width: 48em)')
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.xwide}
      fullScreen={phone}
      title={<ModalHeading title={t`Logs`} />}
      classNames={{ body: 'log-viewer-modal-body' }}
    >
      {opened && <LogViewer />}
    </Modal>
  )
}

function LogViewer() {
  const { t } = useLingui()
  const [source, setSource] = useState(LIVE)
  const [minLevel, setMinLevel] = useState<MinLevel>('all')
  const [component, setComponent] = useState<string | null>(null)
  const [searchDraft, setSearchDraft] = useState('')
  const [search] = useDebouncedValue(searchDraft.trim(), 300)
  const query = useMemo<LogQuery>(
    () => ({ minLevel: minLevel === 'all' ? undefined : minLevel, component: component ?? undefined, search: search || undefined }),
    [minLevel, component, search],
  )

  const files = useLogFiles(true)
  const mainFiles = useMemo(() => (files.data ?? []).filter((f) => f.main), [files.data])
  const sourceOptions = useMemo(
    () => [
      { value: LIVE, label: t`Live` },
      ...mainFiles.map((f) => {
        const date = formatDate(f.modified)
        const size = formatBytes(f.size)
        return { value: f.name, label: t`${date} (${size})` }
      }),
    ],
    [mainFiles, t],
  )

  const live = useLiveLogs(source === LIVE, query)
  const file = useQuery({
    queryKey: ['logs', 'file', source, query],
    queryFn: () => fetchLogFile(source, query),
    enabled: source !== LIVE,
  })

  const entries = source === LIVE ? live.entries : (file.data?.entries ?? [])
  const total = source === LIVE ? live.total : (file.data?.total ?? 0)
  const components = source === LIVE ? live.components : (file.data?.components ?? [])
  const loading = source === LIVE ? live.loading : file.isLoading

  const download = (name?: string) =>
    downloadLogs(name).catch((e: Error) => notifications.show({ message: e.message, color: 'var(--danger)' }))

  const shown = formatNumber(entries.length)
  const totalCount = formatNumber(total)

  return (
    <div className="log-viewer">
      <div className="log-viewer-toolbar">
        <Select
          aria-label={t`Log source`}
          data={sourceOptions}
          value={source}
          onChange={(v) => {
            setSource(v ?? LIVE)
            setComponent(null)
          }}
          allowDeselect={false}
          w={200}
          comboboxProps={{ width: 'max-content', position: 'bottom-start' }}
          styles={{ dropdown: { minWidth: 200 } }}
        />
        <SegmentedControl
          aria-label={t`Minimum level`}
          value={minLevel}
          onChange={(v) => setMinLevel(v as MinLevel)}
          data={[
            { value: 'all', label: t({ message: 'All', context: 'log levels' }) },
            { value: 'INF', label: t({ message: 'Info', context: 'log level and above' }) },
            { value: 'WRN', label: t({ message: 'Warnings', context: 'log level and above' }) },
            { value: 'ERR', label: t({ message: 'Errors', context: 'log level and above' }) },
          ]}
        />
        <Select
          aria-label={t`Component`}
          placeholder={t`Every component`}
          data={components}
          value={component}
          onChange={setComponent}
          searchable
          clearable
          nothingFoundMessage={t`No match`}
          w={190}
          maxDropdownHeight={360}
          comboboxProps={{ width: 'max-content', position: 'bottom-start' }}
          styles={{ dropdown: { minWidth: 190 } }}
        />
        <TextInput
          aria-label={t`Search logs`}
          placeholder={t`Search`}
          leftSection={<IconSearch size={16} />}
          value={searchDraft}
          onChange={(e) => setSearchDraft(e.currentTarget.value)}
          className="log-viewer-search"
        />
        <Group gap={4} wrap="nowrap" ml="auto">
          {source === LIVE && (
            <Tooltip label={live.paused ? t`Resume` : t`Pause`}>
              <ActionIcon
                variant="default"
                size="lg"
                aria-label={live.paused ? t`Resume` : t`Pause`}
                aria-pressed={live.paused}
                onClick={() => live.setPaused(!live.paused)}
              >
                {live.paused ? <IconPlayerPlay size={16} /> : <IconPlayerPause size={16} />}
              </ActionIcon>
            </Tooltip>
          )}
          <Menu position="bottom-end" withinPortal>
            <Menu.Target>
              <Tooltip label={t`Download`}>
                <ActionIcon variant="default" size="lg" aria-label={t`Download`}>
                  <IconDownload size={16} />
                </ActionIcon>
              </Tooltip>
            </Menu.Target>
            <Menu.Dropdown>
              {source !== LIVE && (
                <Menu.Item onClick={() => void download(source)}>
                  <Trans>This file</Trans>
                </Menu.Item>
              )}
              <Menu.Item onClick={() => void download()}>
                <Trans>Every log file (zip)</Trans>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        </Group>
      </div>

      <LogLines entries={entries} loading={loading} follow={source === LIVE} />

      <Text size="xs" c="var(--ink-3)" className="tnum log-viewer-status">
        {entries.length < total ? (
          <Trans>
            Newest {shown} of {totalCount} lines
          </Trans>
        ) : (
          <Trans>{shown} lines</Trans>
        )}
      </Text>
    </div>
  )
}

/**
 * The live buffer, polled for whatever arrived after the newest line already held. A filter change
 * starts over from the newest lines that match.
 */
function useLiveLogs(enabled: boolean, query: LogQuery) {
  const [entries, setEntries] = useState<LogEntry[]>([])
  const [total, setTotal] = useState(0)
  const [components, setComponents] = useState<string[]>([])
  const [loading, setLoading] = useState(true)
  const [paused, setPaused] = useState(false)
  const latest = useRef(0)

  useEffect(() => {
    if (!enabled) return
    let cancelled = false
    latest.current = 0
    setLoading(true)
    fetchLiveLogs(0, query)
      .then((page) => {
        if (cancelled) return
        latest.current = page.latestId
        setEntries(page.entries)
        setTotal(page.total)
        setComponents(page.components)
      })
      .catch(() => {})
      .finally(() => !cancelled && setLoading(false))
    return () => {
      cancelled = true
    }
  }, [enabled, query])

  useEffect(() => {
    if (!enabled || paused) return
    let busy = false
    const timer = window.setInterval(() => {
      if (busy || document.hidden) return
      busy = true
      const after = latest.current
      fetchLiveLogs(after, query)
        .then((page) => {
          if (latest.current !== after) return
          latest.current = page.latestId
          if (page.entries.length === 0) return
          setEntries((prev) => {
            const next = prev.concat(page.entries)
            return next.length > LIVE_KEEP ? next.slice(next.length - LIVE_KEEP) : next
          })
          setTotal((prev) => prev + page.total)
          setComponents((prev) => {
            const added = page.entries.map((e) => e.component).filter((c) => !prev.includes(c))
            return added.length ? [...new Set([...prev, ...added])].sort((a, b) => a.localeCompare(b)) : prev
          })
        })
        .catch(() => {})
        .finally(() => {
          busy = false
        })
    }, POLL_MS)
    return () => window.clearInterval(timer)
  }, [enabled, paused, query])

  return { entries, total, components, loading, paused, setPaused }
}

function LogLines({ entries, loading, follow }: { entries: LogEntry[]; loading: boolean; follow: boolean }) {
  const { t } = useLingui()
  const scroller = useRef<HTMLDivElement>(null)
  const atBottom = useRef(true)
  const [showJump, setShowJump] = useState(false)
  const [expanded, setExpanded] = useState<Set<number>>(() => new Set())

  const scrollToEnd = useCallback(() => {
    const el = scroller.current
    if (el) el.scrollTop = el.scrollHeight
  }, [])

  useLayoutEffect(() => {
    if (atBottom.current) scrollToEnd()
  }, [entries, scrollToEnd])

  useEffect(() => {
    setExpanded(new Set())
    atBottom.current = true
  }, [follow])

  const toggle = (id: number) =>
    setExpanded((prev) => {
      const next = new Set(prev)
      if (next.has(id)) next.delete(id)
      else next.add(id)
      return next
    })

  return (
    <div className="log-viewer-frame">
      <div
        ref={scroller}
        className="log-viewer-lines"
        role="log"
        aria-live={follow ? 'polite' : 'off'}
        aria-relevant="additions"
        aria-label={t`Log lines`}
        tabIndex={0}
        onScroll={(e) => {
          const el = e.currentTarget
          const bottom = el.scrollHeight - el.scrollTop - el.clientHeight < 24
          atBottom.current = bottom
          setShowJump(!bottom)
        }}
      >
        {loading && entries.length === 0 ? (
          <Group justify="center" p="xl">
            <Loader size="sm" />
          </Group>
        ) : entries.length === 0 ? (
          <EmptyState title={t`No log lines match`} />
        ) : (
          entries.map((entry) => (
            <LogLine key={entry.id} entry={entry} expanded={expanded.has(entry.id)} onToggle={() => toggle(entry.id)} />
          ))
        )}
      </div>
      {showJump && entries.length > 0 && (
        <Button
          size="xs"
          variant="default"
          className="log-viewer-jump"
          leftSection={<IconArrowBarToDown size={14} />}
          onClick={() => {
            atBottom.current = true
            setShowJump(false)
            scrollToEnd()
          }}
        >
          <Trans>Newest</Trans>
        </Button>
      )}
    </div>
  )
}

function LogLine({ entry, expanded, onToggle }: { entry: LogEntry; expanded: boolean; onToggle: () => void }) {
  const { t } = useLingui()
  const names = useLevelNames()
  const hasException = !!entry.exception
  const copy = async () => {
    const text = [
      `${entry.time} [${entry.level}] ${entry.component}: ${entry.message}`,
      entry.exception ?? '',
    ]
      .filter(Boolean)
      .join('\n')
    const ok = await copyText(text)
    notifications.show({ message: ok ? now`Copied` : now`Could not copy`, color: ok ? 'var(--ok)' : 'var(--danger)' })
  }

  return (
    <div className="log-line" data-level={entry.level} data-expanded={expanded || undefined}>
      <div className="log-line-row">
        <span className="log-line-time tnum" title={entry.time}>
          {formatTimeWithSeconds(entry.time)}
        </span>
        <span className="log-line-level" title={names[entry.level]}>
          {entry.level}
        </span>
        <span className="log-line-component">{entry.component}</span>
        <span className="log-line-message">
          {entry.message}
          {hasException && (
            <>
              {' '}
              <UnstyledButton className="log-line-more" onClick={onToggle} aria-expanded={expanded}>
                {expanded ? t`Hide exception` : t`Show exception`}
              </UnstyledButton>
            </>
          )}
        </span>
      </div>
      <ActionIcon
        variant="subtle"
        color="var(--neutral)"
        size="sm"
        className="log-line-copy"
        aria-label={t`Copy line`}
        onClick={() => void copy()}
      >
        <IconCopy size={14} />
      </ActionIcon>
      {expanded && entry.exception && <pre className="log-line-exception">{entry.exception}</pre>}
    </div>
  )
}
