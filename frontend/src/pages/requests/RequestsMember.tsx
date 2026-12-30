import { useRef, useState } from 'react'
import { Skeleton, Text } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useSeriesRequests, type SeriesRequest } from '../../api/requests'
import { useAuth } from '../../auth/AuthProvider'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, StaleNote, listState } from '../../components/ui/ListState'
import { PageHeader } from '../../components/ui/PageHeader'
import { Panel } from '../../components/ui/Panel'
import { Reflow } from '../../components/ui/Reflow'
import { SectionHeader } from '../../components/ui/SectionHeader'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { IconInbox } from '../../lib/icons'
import { goToOnPage } from '../../lib/pageScroll'
import { useLastExit } from '../../lib/reflow'
import { AskAgainModal } from './AskAgainModal'
import { AskCard } from './AskCard'
import { MemberRequestRow } from './MemberRequestRow'
import { canAskAgain, inOrder } from './track'
import { useLinkedRequest } from './useLinkedRequest'
import { useTakeBack } from './useTakeBack'
import '../../styles/requests-member.css'

/** Asking for a series and following what you asked for. For everybody who is no admin. */
export function RequestsMember() {
  const { t } = useLingui()
  const { can } = useAuth()
  const query = useSeriesRequests('all')
  const { data: requests, error, refetch, isFetching } = query
  const phase = listState(query)
  const takeBack = useTakeBack()
  const [asking, setAsking] = useState<SeriesRequest | null>(null)
  const list = useRef<HTMLUListElement>(null)
  const pointed = useLinkedRequest(query, ({ id }) => {
    const row = list.current?.querySelector<HTMLElement>(`[data-request="${id}"]`)
    if (row) goToOnPage(row, 'instant')
  })
  const rows = inOrder(requests ?? [])
  // The panel stays until the last one has left it.
  const showList = useLastExit(rows.length)

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader compact title={t`Requests`} />
      <AskCard requests={requests} failed={phase === 'error' || phase === 'offline'} />

      {phase === 'pending' ? (
        <Panel p={0} className="request-frame request-yours delayed-fallback" aria-hidden>
          <div className="request-list">
            {[0, 1, 2].map((i) => (
              <div key={i} className="request-mine">
                <div className="series-line" data-size="lg">
                  <Skeleton w={56} h={84} radius="var(--radius-thumb)" />
                  <div className="series-line-text">
                    <Skeleton h={14} w="60%" />
                    <Skeleton h={12} w="40%" mt={10} />
                  </div>
                </div>
                <div className="request-mine-state">
                  <Skeleton h={18} />
                </div>
              </div>
            ))}
          </div>
        </Panel>
      ) : phase === 'offline' ? (
        <EmptyState compact framed title={t`Not available offline`} />
      ) : phase === 'error' ? (
        <ListError title={t`Couldn't load requests`} error={error} onRetry={refetch} retrying={isFetching} />
      ) : showList ? (
        <section className="request-yours">
          <SectionHeader icon={IconInbox} title={t`Yours`} count={rows.length} />
          <StaleNote query={query} />
          <Panel p={0} className="request-frame">
            <ul className="request-list" ref={list}>
              <Reflow within={list} kind="row">
                {rows.map((r) => (
                  <MemberRequestRow
                    key={r.id}
                    request={r}
                    pointed={pointed === r.id}
                    askAgain={canAskAgain(r, rows)}
                    onTakeBack={(request) => void takeBack(request)}
                    onAskAgain={setAsking}
                  />
                ))}
              </Reflow>
            </ul>
          </Panel>
        </section>
      ) : (
        <>
          <StaleNote query={query} />
          <Text size="sm" c="var(--ink-3)" mt="md">
            {can('AddSeries') ? (
              <Trans>You can add series yourself, so there is nothing to wait for here.</Trans>
            ) : (
              <Trans>What you ask for shows up here, and you can follow it until it's ready to read.</Trans>
            )}
          </Text>
        </>
      )}

      <AskAgainModal request={asking} onClose={() => setAsking(null)} />
    </SurfaceFrame>
  )
}
