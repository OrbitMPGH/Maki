import { useCallback, useEffect, useRef, useState, type ReactNode, type RefObject } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Button, Skeleton } from '@mantine/core'
import { t as now } from '@lingui/core/macro'
import { Trans, useLingui } from '@lingui/react/macro'
import { apiPost } from '../../../api/apiHelpers'
import {
  CONNECTION_TESTS_KEY,
  useConnectionSettings,
  useIndexerSettings,
  useSourceProxy,
  useSources,
  type ConnectionTestKey,
  type SourceProxyTestResult,
} from '../../../api/hooks'
import { UnsavedSettingsContext, useUnsavedInside } from '../../../components/settings/SaveButton'
import { TestingServiceContext } from '../../../components/settings/serviceRows'
import { formatList } from '../../../format'
import { useLabel } from '../../../i18n-context'
import { announce } from '../../../lib/announce'
import { notifications } from '../../../lib/toast'
import { DownloadClientCard, FlareSolverrCard, IndexerSection, MadokamiCard, SourceProxyCard } from '../DownloadCards'
import { sayProxyWarning } from '../proxyWarning'
import { SETTINGS_ENTRIES } from '../registry'
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'

const CARDS = {
  flaresolverr: <FlareSolverrCard />,
  indexer: <IndexerSection />,
  downloadclient: <DownloadClientCard />,
  madokami: <MadokamiCard />,
  'source-proxy': <SourceProxyCard />,
}
type ServiceId = keyof typeof CARDS
const ORDER = Object.keys(CARDS) as ServiceId[]

interface SavedTest {
  id: ServiceId
  key: ConnectionTestKey
  path: string
  /** Fields left out are the saved ones: the server fills them in. */
  body: object
  /** Something it needs isn't there yet, so there is nothing to try. */
  incomplete?: boolean
  onAnswer?: (answer: unknown) => void
}

/** What is set up, and how each of those is tested as it is saved. Undefined until all of it is known. */
function useSavedServices() {
  const flaresolverr = useConnectionSettings<{ url: string | null }>('flaresolverr')
  const indexer = useIndexerSettings()
  const client = useConnectionSettings<{ url: string | null }>('downloadclient')
  const madokami = useConnectionSettings<{ username: string | null; password: string | null }>('madokami')
  const proxy = useSourceProxy()
  const { data: sources } = useSources()

  // One that couldn't load counts as not set up, and one that waits for the network does not hold the rest back.
  const known = [flaresolverr, indexer, client, madokami, proxy].every((q) => !q.isPending || q.fetchStatus === 'paused')
  const chosen = proxy.data?.sources ?? []
  const [first] = chosen
  // Without the list of sources the first one stands for itself.
  const through = sources
    ? sources.find((s) => chosen.includes(s.name) && s.provider !== 'suwayomi')
    : first
      ? { name: first, displayName: first }
      : undefined
  const backend = indexer.data?.backend
  const setUp = new Set<ServiceId>()
  if (flaresolverr.data?.url) setUp.add('flaresolverr')
  if (indexer.data?.url) setUp.add('indexer')
  if (client.data?.url) setUp.add('downloadclient')
  if (madokami.data?.username && madokami.data.password) setUp.add('madokami')
  if (proxy.data?.url) setUp.add('source-proxy')

  const tests: SavedTest[] = []
  if (setUp.has('flaresolverr')) tests.push({ id: 'flaresolverr', key: 'flaresolverr', path: '/settings/flaresolverr/test', body: {} })
  if (setUp.has('indexer') && backend) {
    tests.push({
      id: 'indexer',
      key: `indexer:${backend}`,
      path: '/settings/indexer/test',
      body: { backend },
      incomplete: !indexer.data?.apiKey,
    })
  }
  if (setUp.has('downloadclient')) {
    tests.push({ id: 'downloadclient', key: 'downloadclient', path: '/settings/downloadclient/test', body: {} })
  }
  if (setUp.has('madokami')) tests.push({ id: 'madokami', key: 'madokami', path: '/settings/madokami/test', body: {} })
  if (setUp.has('source-proxy')) {
    tests.push({
      id: 'source-proxy',
      key: 'sourceproxy',
      path: '/settings/source-proxy/test',
      body: { source: through?.name },
      // It is tried against the site of a source that goes through it.
      incomplete: !through,
      onAnswer: (answer) => through && sayProxyWarning(answer as SourceProxyTestResult, through.displayName),
    })
  }
  return { known, setUp, tests }
}

/** The services sources and downloads go through. Those that are set up come first. */
export function ConnectionsGroup() {
  const { known, setUp, tests } = useSavedServices()
  // Decided once: a service that is set up here stays where it is until the tab is opened again.
  const [order, setOrder] = useState<ServiceId[] | null>(null)
  if (!order && known) setOrder([...ORDER.filter((id) => setUp.has(id)), ...ORDER.filter((id) => !setUp.has(id))])

  const typed = useRef(new Set<ServiceId>())
  const onTyped = useCallback((id: ServiceId, unsaved: boolean) => {
    if (unsaved) typed.current.add(id)
    else typed.current.delete(id)
  }, [])
  const [testing, setTesting] = useState<ConnectionTestKey | null>(null)

  return (
    <TestingServiceContext value={testing}>
      <SettingsGroup
        section="connections"
        actions={<TestAll tests={tests} typed={typed} testing={testing} onTesting={setTesting} />}
      >
        {order
          ? order.map((id) => (
              <ServicePlace key={id} id={id} onTyped={onTyped}>
                {CARDS[id]}
              </ServicePlace>
            ))
          : ORDER.map((id) => (
              <div key={id} className="service-wait-row delayed-fallback" aria-busy>
                <Skeleton h={32} w={32} radius="md" />
                <Skeleton h={14} w={180} maw="60%" radius="sm" />
              </div>
            ))}
      </SettingsGroup>
    </TestingServiceContext>
  )
}

function ServicePlace({
  id,
  onTyped,
  children,
}: {
  id: ServiceId
  onTyped: (id: ServiceId, unsaved: boolean) => void
  children: ReactNode
}) {
  const [unsaved, relay] = useUnsavedInside()
  useEffect(() => {
    onTyped(id, unsaved)
    return () => onTyped(id, false)
  }, [onTyped, id, unsaved])
  return (
    <UnsavedSettingsContext value={relay}>
      <SettingsPlace entry={id} as="fold">
        {children}
      </SettingsPlace>
    </UnsavedSettingsContext>
  )
}

/** Tests every service as it is saved, one after the other. Each row says how its own went, a message which were left out. */
function TestAll({
  tests,
  typed,
  testing,
  onTesting,
}: {
  tests: SavedTest[]
  /** Those with something typed that is not saved: a test would speak for other values than the ones on screen. */
  typed: RefObject<ReadonlySet<ServiceId>>
  testing: ConnectionTestKey | null
  onTesting: (key: ConnectionTestKey | null) => void
}) {
  const { t } = useLingui()
  const renderLabel = useLabel()
  const queryClient = useQueryClient()
  const here = useRef(false)
  useEffect(() => {
    here.current = true
    return () => {
      here.current = false
    }
  }, [])

  const run = async () => {
    const names = (some: SavedTest[]) =>
      formatList(some.map(({ id }) => renderLabel(SETTINGS_ENTRIES.find((entry) => entry.id === id)!.title)))
    const edited = tests.filter((test) => typed.current.has(test.id))
    const incomplete = tests.filter((test) => test.incomplete && !edited.includes(test))
    const due = tests.filter((test) => !edited.includes(test) && !incomplete.includes(test))
    const editedNames = names(edited)
    const incompleteNames = names(incomplete)
    if (edited.length > 0) {
      notifications.show({ message: now`Not tested because of unsaved changes: ${editedNames}`, color: 'var(--warn)' })
    }
    if (incomplete.length > 0) {
      notifications.show({ message: now`Not tested because something is missing: ${incompleteNames}`, color: 'var(--warn)' })
    }
    if (due.length === 0) return
    let connected = 0
    let failing = 0
    for (const test of due) {
      if (!here.current) return
      onTesting(test.key)
      try {
        const answer = await apiPost<unknown>(test.path, test.body)
        connected++
        if (here.current) test.onAnswer?.(answer)
      } catch {
        failing++
      }
      await queryClient.invalidateQueries({ queryKey: CONNECTION_TESTS_KEY })
    }
    if (!here.current) return
    onTesting(null)
    announce(t`Tests done. Connected: ${connected}. Failing: ${failing}.`)
  }

  return (
    <Button size="xs" variant="light" loading={testing !== null} disabled={tests.length === 0} onClick={() => void run()}>
      <Trans>Test all</Trans>
    </Button>
  )
}
