import { useCallback, useEffect, useRef, useState, type ReactNode, type RefObject } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { Button, Skeleton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { apiPost } from '../../../api/apiHelpers'
import {
  CONNECTION_TESTS_KEY,
  useConnectionSettings,
  useIndexerSettings,
  useSourceProxy,
  useSources,
  type ConnectionTestKey,
} from '../../../api/hooks'
import { UnsavedSettingsContext, useUnsavedInside } from '../../../components/settings/SaveButton'
import { TestingServiceContext } from '../../../components/settings/serviceRows'
import { announce } from '../../../lib/announce'
import { DownloadClientCard, FlareSolverrCard, IndexerSection, MadokamiCard, SourceProxyCard } from '../DownloadCards'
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
  const through = proxy.data?.sources.find((name) =>
    sources?.some((s) => s.name === name && s.provider !== 'suwayomi'),
  )
  const backend = indexer.data?.backend
  const setUp = new Set<ServiceId>()
  if (flaresolverr.data?.url) setUp.add('flaresolverr')
  if (indexer.data?.url) setUp.add('indexer')
  if (client.data?.url) setUp.add('downloadclient')
  if (madokami.data?.username && madokami.data.password) setUp.add('madokami')
  if (proxy.data?.url) setUp.add('source-proxy')

  const tests: SavedTest[] = []
  if (setUp.has('flaresolverr')) tests.push({ id: 'flaresolverr', key: 'flaresolverr', path: '/settings/flaresolverr/test', body: {} })
  if (backend && indexer.data?.url && indexer.data.apiKey) {
    tests.push({ id: 'indexer', key: `indexer:${backend}`, path: '/settings/indexer/test', body: { backend } })
  }
  if (setUp.has('downloadclient')) {
    tests.push({ id: 'downloadclient', key: 'downloadclient', path: '/settings/downloadclient/test', body: {} })
  }
  if (setUp.has('madokami')) tests.push({ id: 'madokami', key: 'madokami', path: '/settings/madokami/test', body: {} })
  // The proxy is tried against a source's site, so without one there is nothing to try.
  if (setUp.has('source-proxy') && through) {
    tests.push({ id: 'source-proxy', key: 'sourceproxy', path: '/settings/source-proxy/test', body: { source: through } })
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

/** Tests every service as it is saved, one after the other. Each row says how its own went. */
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
  const queryClient = useQueryClient()
  const here = useRef(false)
  useEffect(() => {
    here.current = true
    return () => {
      here.current = false
    }
  }, [])

  const run = async () => {
    const due = tests.filter((test) => !typed.current.has(test.id))
    const leftOut = tests.length - due.length
    let connected = 0
    let failing = 0
    for (const test of due) {
      if (!here.current) return
      onTesting(test.key)
      try {
        await apiPost(test.path, test.body)
        connected++
      } catch {
        failing++
      }
      await queryClient.invalidateQueries({ queryKey: CONNECTION_TESTS_KEY })
    }
    if (!here.current) return
    onTesting(null)
    announce(
      leftOut > 0
        ? t`Tests done. Connected: ${connected}. Failing: ${failing}. Not saved and not tested: ${leftOut}.`
        : t`Tests done. Connected: ${connected}. Failing: ${failing}.`,
    )
  }

  return (
    <Button size="xs" variant="light" loading={testing !== null} disabled={tests.length === 0} onClick={() => void run()}>
      <Trans>Test all</Trans>
    </Button>
  )
}
