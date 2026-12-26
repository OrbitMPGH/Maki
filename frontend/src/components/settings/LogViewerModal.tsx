import { memo, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { Plural, Trans, useLingui } from '@lingui/react/macro'
import { t as now } from '@lingui/core/macro'
import { ActionIcon, Button, Group, SegmentedControl, Select, Text, UnstyledButton } from '@mantine/core'
import { useDebouncedValue } from '@mantine/hooks'
import { useQuery } from '@tanstack/react-query'
import {
  IconArrowBarToDown,
  IconCopy,
  IconDownload,
  IconPlayerPause,
  IconPlayerPlay,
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
import { Menu } from '../ui/Menu'
import { Modal } from '../ui/Modal'
import { MODAL_SIZE } from '../ui/modalSizes'
import { DelayedLoader } from '../ui/DelayedLoader'
import { EmptyState } from '../ui/EmptyState'
import { SearchInput } from '../ui/SearchInput'
import { errorText } from '../../api/errorText'
import { copyText } from '../../lib/clipboard'
import { notifications } from '../../lib/toast'
import { formatBytes, formatDateTime, formatNumber, formatTimeWithSeconds } from '../../format'
import { Tooltip } from '../ui/Tooltip'

const LIVE = 'live'
const POLL_MS = 2000
/** Failed first live loads before the view says so and waits for Retry. */
const FIRST_LOAD_TRIES = 4
/** The most live lines kept on screen; older ones drop off the top as new ones arrive. */
const LIVE_KEEP = 3000

type MinLevel = 'all' | 'INF' | 'WRN' | 'ERR'

function useLevelNames(): Record<LogLevelCode, string> {
  const { t, i18n } = useLingui()
  return useMemo(
    () => ({
      VRB: t({ message: 'Verbose', context: 'log level' }),
      DBG: t({ message: 'Debug', context: 'log level' }),
      INF: t({ message: 'Information', context: 'log level' }),
      WRN: t({ message: 'Warning', context: 'log level' }),
      ERR: t({ message: 'Error', context: 'log level' }),
      FTL: t({ message: 'Fatal', context: 'log level' }),
    }),
    [t, i18n.locale],
  )
}

function lineText(entry: LogEntry) {
  const head = `${entry.time} [${entry.level}] ${entry.component}: ${entry.message}`
  return entry.exception ? `${head}\n${entry.exception}` : head
}

async function copyLines(entries: LogEntry[]) {
  const ok = await copyText(entries.map(lineText).join('\n'))
  notifications.show({ message: ok ? now`Copied` : now`Could not copy`, color: ok ? 'var(--ok)' : 'var(--danger)' })
}

function download(name?: string) {
  void downloadLogs(name).catch((e: Error) => notifications.show({ message: e.message, color: 'var(--danger)' }))
}

export function LogViewerModal({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useLingui()
  return (
    <Modal
      opened={opened}
      onClose={onClose}
      size={MODAL_SIZE.xwide}
      phone="full"
      title={<ModalHeading title={t`Logs`} />}
    >
      {opened && <LogViewer />}
    </Modal>
  )
}

function LogViewer() {
  const { t, i18n } = useLingui()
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
  // Date and time of the last write, so two segments of one day read differently.
  const sourceOptions = useMemo(
    () => [
      { value: LIVE, label: t`Live` },
      ...mainFiles.map((f) => {
        const written = formatDateTime(f.modified)
        const size = formatBytes(f.size)
        return { value: f.name, label: t`${written} (${size})` }
      }),
    ],
    [mainFiles, t, i18n.locale],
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
  const loading = source === LIVE ? live.loading && !live.failure : file.isLoading
  const failed =
    source === LIVE
      ? live.failure
        ? { error: live.failure.error, retrying: live.loading, retry: live.retry }
        : undefined
      : file.isError && !file.data
        ? { error: file.error, retrying: file.isRefetching, retry: () => void file.refetch() }
        : undefined

  const shown = formatNumber(entries.length)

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
          w={280}
          comboboxProps={{ width: 'max-content', position: 'bottom-start' }}
          styles={{ dropdown: { minWidth: 280 } }}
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
        <SearchInput
          aria-label={t`Search logs`}
          placeholder={t`Search`}
          value={searchDraft}
          onChange={(e) => setSearchDraft(e.currentTarget.value)}
          onClear={() => setSearchDraft('')}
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
          <Menu position="bottom-end" withinPortal sheetTitle={t`Copy or download`}>
            <Menu.Target>
              <Tooltip label={t`Copy or download`}>
                <ActionIcon variant="default" size="lg" aria-label={t`Copy or download`}>
                  <IconDownload size={16} />
                </ActionIcon>
              </Tooltip>
            </Menu.Target>
            <Menu.Dropdown>
              <Menu.Item leftSection={<IconCopy size={16} />} disabled={entries.length === 0} onClick={() => void copyLines(entries)}>
                <Trans>Copy shown lines</Trans>
              </Menu.Item>
              {source !== LIVE && (
                <Menu.Item leftSection={<IconDownload size={16} />} onClick={() => download(source)}>
                  <Trans>Download this file</Trans>
                </Menu.Item>
              )}
              <Menu.Item leftSection={<IconDownload size={16} />} onClick={() => download()}>
                <Trans>Download every log file (zip)</Trans>
              </Menu.Item>
            </Menu.Dropdown>
          </Menu>
        </Group>
      </div>

      <LogLines key={source} entries={entries} loading={loading} failed={failed} />

      <Text size="xs" c="var(--ink-3)" className="log-viewer-status">
        {(loading || failed) && entries.length === 0 ? (
          '\u00a0'
        ) : entries.length < total ? (
          <Plural value={total} one={`Newest ${shown} of # line`} other={`Newest ${shown} of # lines`} />
        ) : (
          <Plural value={entries.length} one="# line" other="# lines" />
        )}
      </Text>
    </div>
  )
}

interface LiveState {
  entries: LogEntry[]
  total: number
  components: string[]
}

const EMPTY: LiveState = { entries: [], total: 0, components: [] }

/**
 * The live buffer, polled for whatever arrived after the newest line already held. A filter change
 * starts over from the newest lines that match, and a response from before it is dropped: each load
 * takes a generation, and only the current one may write. Polling for a generation starts once its
 * first load has landed. When the server answers with another run id it has restarted and sent the
 * newest lines of the new run instead, which replace the list.
 */
function useLiveLogs(enabled: boolean, query: LogQuery) {
  const [state, setState] = useState<LiveState>(EMPTY)
  const [loading, setLoading] = useState(true)
  const [paused, setPaused] = useState(false)
  const [ready, setReady] = useState(0)
  const [failure, setFailure] = useState<{ error: unknown } | null>(null)
  const [attempt, setAttempt] = useState(0)
  const generation = useRef(0)
  const cursor = useRef<{ after: number; runId?: string }>({ after: 0 })

  useEffect(() => {
    if (!enabled) return
    const gen = ++generation.current
    cursor.current = { after: 0 }
    setLoading(true)
    let stopped = false
    let retry: number | undefined
    let failures = 0
    // Polling waits for a first load, so a failed one is tried again, less often each time and not
    // while the tab is hidden, until the view gives up and offers Retry.
    const onVisible = () => {
      if (document.hidden) return
      document.removeEventListener('visibilitychange', onVisible)
      load()
    }
    const load = () => {
      fetchLiveLogs(0, undefined, query)
        .then((page) => {
          if (stopped || gen !== generation.current) return
          cursor.current = { after: page.latestId, runId: page.runId ?? undefined }
          setState({ entries: page.entries, total: page.total, components: page.components })
          setReady(gen)
          setFailure(null)
          setLoading(false)
        })
        .catch((error: unknown) => {
          if (stopped || gen !== generation.current) return
          if (++failures >= FIRST_LOAD_TRIES) {
            setFailure({ error })
            setLoading(false)
            return
          }
          retry = window.setTimeout(() => {
            if (document.hidden) document.addEventListener('visibilitychange', onVisible)
            else load()
          }, POLL_MS * 2 ** (failures - 1))
        })
    }
    load()
    return () => {
      stopped = true
      window.clearTimeout(retry)
      document.removeEventListener('visibilitychange', onVisible)
    }
  }, [enabled, query, attempt])

  useEffect(() => {
    if (!enabled || paused || ready === 0 || ready !== generation.current) return
    const gen = ready
    let stopped = false
    let busy = false
    const timer = window.setInterval(() => {
      if (busy || document.hidden) return
      busy = true
      const { after, runId } = cursor.current
      fetchLiveLogs(after, runId, query)
        .then((page) => {
          if (stopped || gen !== generation.current) return
          cursor.current = { after: page.latestId, runId: page.runId ?? undefined }
          if (page.runId !== runId) {
            setState({ entries: page.entries, total: page.total, components: page.components })
            return
          }
          if (page.entries.length === 0) return
          setState((prev) => {
            const joined = prev.entries.concat(page.entries)
            const added = page.entries.map((e) => e.component).filter((c) => !prev.components.includes(c))
            return {
              entries: joined.length > LIVE_KEEP ? joined.slice(joined.length - LIVE_KEEP) : joined,
              total: prev.total + page.total,
              components: added.length
                ? [...new Set([...prev.components, ...added])].sort((a, b) => a.localeCompare(b))
                : prev.components,
            }
          })
        })
        .catch(() => {})
        .finally(() => {
          busy = false
        })
    }, POLL_MS)
    return () => {
      stopped = true
      window.clearInterval(timer)
    }
  }, [enabled, paused, ready, query])

  const retry = useCallback(() => setAttempt((n) => n + 1), [])
  return { ...state, loading, paused, setPaused, failure, retry }
}

function LogLines({
  entries,
  loading,
  failed,
}: {
  entries: LogEntry[]
  loading: boolean
  failed?: { error: unknown; retrying: boolean; retry: () => void }
}) {
  const { t } = useLingui()
  const names = useLevelNames()
  const scroller = useRef<HTMLDivElement>(null)
  const atBottom = useRef(true)
  const [showJump, setShowJump] = useState(false)
  const [expanded, setExpanded] = useState<ReadonlySet<number>>(() => new Set())

  const scrollToEnd = useCallback(() => {
    const el = scroller.current
    if (el) el.scrollTop = el.scrollHeight
  }, [])

  useLayoutEffect(() => {
    if (atBottom.current) scrollToEnd()
  }, [entries, scrollToEnd])

  const toggle = useCallback(
    (id: number) =>
      setExpanded((prev) => {
        const next = new Set(prev)
        if (next.has(id)) next.delete(id)
        else next.add(id)
        return next
      }),
    [],
  )

  return (
    <div className="log-viewer-frame">
      {/* role="log" is a polite live region by default; a busy log would talk without end. */}
      <div
        ref={scroller}
        className="log-viewer-lines"
        role="log"
        aria-live="off"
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
          <DelayedLoader py={32} size="sm" />
        ) : failed ? (
          <EmptyState
            compact
            title={t`Couldn't load this section`}
            description={errorText(failed.error)}
            actionLabel={failed.retrying ? t`Retrying…` : t`Retry`}
            onAction={failed.retry}
          />
        ) : entries.length === 0 ? (
          <EmptyState title={t`No log lines match`} />
        ) : (
          entries.map((entry) => (
            <LogLine
              key={entry.id}
              entry={entry}
              levelName={names[entry.level]}
              expanded={expanded.has(entry.id)}
              onToggle={toggle}
            />
          ))
        )}
      </div>
      {showJump && entries.length > 0 && (
        <Button
          size="xs"
          variant="default"
          className="log-viewer-jump"
          leftSection={<IconArrowBarToDown size={16} />}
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

/**
 * One line. Memoised because a poll re-renders the list. The copy button is out of the tab order,
 * or a keyboard user would tab through every line to leave the list; "Copy shown lines" in the
 * toolbar menu covers the keyboard.
 */
const LogLine = memo(function LogLine({
  entry,
  levelName,
  expanded,
  onToggle,
}: {
  entry: LogEntry
  levelName: string
  expanded: boolean
  onToggle: (id: number) => void
}) {
  const { t } = useLingui()
  const hasDetails = !!entry.exception

  return (
    <div className="log-line" data-level={entry.level} data-expanded={expanded || undefined}>
      <div className="log-line-row">
        <span className="log-line-time tnum" title={entry.time}>
          {formatTimeWithSeconds(entry.time)}
        </span>
        <span className="log-line-level" title={levelName}>
          {entry.level}
        </span>
        <span className="log-line-component">{entry.component}</span>
        <span className="log-line-message">
          {entry.message}
          {hasDetails && (
            <>
              {' '}
              <UnstyledButton className="log-line-more" onClick={() => onToggle(entry.id)} aria-expanded={expanded}>
                {expanded ? t`Hide details` : t`Show details`}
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
        tabIndex={-1}
        onClick={() => void copyLines([entry])}
      >
        <IconCopy size={16} />
      </ActionIcon>
      {expanded && entry.exception && <pre className="log-line-exception">{entry.exception}</pre>}
    </div>
  )
})
