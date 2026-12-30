import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Skeleton, Tabs } from '@mantine/core'
import { useQueryClient } from '@tanstack/react-query'
import { Trans, useLingui } from '@lingui/react/macro'
import { errorText } from '../../api/errorText'
import {
  useDeleteSeriesRequest,
  useKeepSeriesRequest,
  useRequestsMissing,
  useSeriesRequests,
  type SeriesRequest,
} from '../../api/requests'
import { EmptyState } from '../../components/ui/EmptyState'
import { ListError, StaleNote, listState } from '../../components/ui/ListState'
import { PageHeader } from '../../components/ui/PageHeader'
import { Panel } from '../../components/ui/Panel'
import { SurfaceFrame } from '../../components/ui/SurfaceFrame'
import { TabStage } from '../../components/ui/TabStage'
import { formatNumber } from '../../format'
import { announce } from '../../lib/announce'
import { goToOnPage } from '../../lib/pageScroll'
import { forget, willLeave, willReturn } from '../../lib/reflow'
import { notifications } from '../../lib/toast'
import '../../styles/requests.css'
import { AnsweredList } from './AnsweredList'
import { storeRequest } from './cache'
import { byAnswered, decideList, tabOf, type Answer, type RequestTab } from './decide'
import { DecideList, type FocusPlan } from './DecideList'
import { RemoveRequestDialog } from './RemoveRequestDialog'
import { useAnswerText } from './useAnswerText'
import { useLinkedRequest } from './useLinkedRequest'

const NO_ANSWERS: ReadonlyMap<number, Answer> = new Map()

/** Everybody's requests: the ones to decide on, those on their way, and how the others ended. */
export function RequestsAdmin() {
  const { t } = useLingui()
  const queryClient = useQueryClient()
  const requestsQuery = useSeriesRequests('all')
  const { data: requests, error, refetch, isFetching, dataUpdatedAt: now } = requestsQuery
  const { data: missing } = useRequestsMissing()
  const remove = useDeleteSeriesRequest()
  const keep = useKeepSeriesRequest()
  const textOf = useAnswerText()

  const [tab, setTab] = useState<RequestTab>('decide')
  const [answers, setAnswers] = useState(NO_ANSWERS)
  const [held, setHeld] = useState<ReadonlySet<number>>(() => new Set())
  const [removing, setRemoving] = useState<SeriesRequest | null>(null)
  const plan = useRef<FocusPlan | null>(null)

  const open = (next: RequestTab) => {
    if (next === tab) return
    // The lines have been read once their tab is left.
    if (tab === 'decide') setAnswers(NO_ANSWERS)
    setTab(next)
  }

  /* --- A request a notification leads to --- */
  const goingTo = useRef<number | null>(null)
  const stage = useRef<HTMLDivElement>(null)

  const arrive = () => {
    const id = goingTo.current
    // The open body is the first one; an old one may still be fading out behind it.
    const el = stage.current?.firstElementChild?.querySelector<HTMLElement>(`[data-request="${id}"], [data-answer="${id}"]`)
    if (id === null || !el) return
    goingTo.current = null
    goToOnPage(el, 'instant')
  }
  const lead = (request: SeriesRequest, where: RequestTab) => {
    goingTo.current = request.id
    if (where === tab) arrive()
    else open(where)
  }
  const pointed = useLinkedRequest(requestsQuery, (found) => lead(found, answers.has(found.id) ? 'decide' : tabOf(found, now)))

  /* --- Answers --- */
  const onHold = useCallback((id: number, on: boolean) => {
    setHeld((before) => {
      const next = new Set(before)
      if (on) next.add(id)
      else next.delete(id)
      return next
    })
  }, [])
  const latestText = useRef(textOf)
  useEffect(() => {
    latestText.current = textOf
  })
  const onAnswer = useCallback((answer: Answer, focusWasHere: boolean) => {
    const { id, title } = answer.request
    willLeave(`request:${id}`)
    if (focusWasHere) plan.current = { id, to: 'next' }
    setAnswers((before) => new Map(before).set(id, answer))
    announce(`${title}: ${latestText.current(answer)}`)
  }, [])

  const [bringing, setBringing] = useState<number | null>(null)
  /** Ends the wait of one kept for later. */
  const bringBack = async (id: number): Promise<SeriesRequest | null> => {
    setBringing(id)
    try {
      const result = await keep.mutateAsync({ id, keep: false })
      storeRequest(queryClient, result)
      return result
    } catch (failure) {
      notifications.show({ message: errorText(failure), color: 'var(--danger)' })
      return null
    } finally {
      setBringing(null)
    }
  }
  const undo = async (id: number) => {
    if (!(await bringBack(id))) return
    willLeave(`answer:${id}`)
    willReturn(`request:${id}`)
    plan.current = { id, to: 'card' }
    setAnswers((before) => {
      const next = new Map(before)
      next.delete(id)
      return next
    })
  }
  const decideNow = async (request: SeriesRequest) => {
    const result = await bringBack(request.id)
    if (result) lead(result, 'decide')
  }

  const removingId = remove.isPending ? remove.variables : null
  useEffect(() => {
    if (removingId !== null) willLeave(`request:${removingId}`)
  }, [removingId])
  const failedId = remove.isError ? remove.variables : null
  useEffect(() => {
    if (failedId !== null) forget(`request:${failedId}`)
  }, [failedId])

  /* --- What each tab holds --- */
  const phase = listState(requestsQuery)
  const lists = useMemo(() => {
    const all = requests ?? []
    const of = (which: RequestTab) => all.filter((r) => tabOf(r, now) === which)
    return { decide: of('decide'), way: of('way').sort(byAnswered), done: of('done').sort(byAnswered) }
  }, [requests, now])
  const deciding = useMemo(() => decideList(requests ?? [], answers, held, now), [requests, answers, held, now])
  const count = (which: RequestTab) =>
    lists[which].length > 0 && <span className="series-tab-count tnum">{formatNumber(lists[which].length)}</span>

  return (
    <SurfaceFrame pageStyle="operational">
      <PageHeader compact title={t`Requests`} />
      <Tabs
        value={tab}
        onChange={(value) => value && open(value as RequestTab)}
        variant="unstyled"
        classNames={{ list: 'series-tabs page-tabs', tab: 'series-tab' }}
      >
        <Tabs.List>
          <Tabs.Tab value="decide">
            <Trans>To decide</Trans>
            {count('decide')}
          </Tabs.Tab>
          <Tabs.Tab value="way">
            <Trans>On their way</Trans>
            {count('way')}
          </Tabs.Tab>
          <Tabs.Tab value="done">
            <Trans>Done</Trans>
            {count('done')}
          </Tabs.Tab>
        </Tabs.List>

        <TabStage ref={stage} value={tab} panel onShown={arrive}>
          <StaleNote query={requestsQuery} />
          {phase === 'pending' ? (
            <SkeletonCards />
          ) : phase === 'offline' ? (
            <EmptyState compact framed title={t`Not available offline`} />
          ) : phase === 'error' ? (
            <ListError title={t`Couldn't load requests`} error={error} onRetry={refetch} retrying={isFetching} />
          ) : tab === 'decide' ? (
            <DecideList
              items={deciding}
              requests={requests!}
              answers={answers}
              missing={missing}
              pointed={pointed}
              undoing={bringing}
              plan={plan}
              onHold={onHold}
              onAnswer={onAnswer}
              onRemove={setRemoving}
              onUndo={(id) => void undo(id)}
            />
          ) : (
            <AnsweredList
              key={tab}
              items={lists[tab]}
              empty={tab === 'way' ? t`Nothing is on its way` : t`Nothing is done yet`}
              onItsWay={tab === 'way'}
              pointed={pointed}
              busy={bringing ?? removingId}
              onDecideNow={(request) => void decideNow(request)}
              onRemove={setRemoving}
            />
          )}
        </TabStage>
      </Tabs>
      <RemoveRequestDialog request={removing} onClose={() => setRemoving(null)} remove={remove} />
    </SurfaceFrame>
  )
}

function SkeletonCards() {
  return (
    <div className="requests-cards" aria-hidden>
      {[0, 1].map((i) => (
        <Panel key={i} p="md" className="requests-card">
          <Skeleton className="requests-card-cover" />
          <div>
            <Skeleton h={18} w="45%" />
            <Skeleton h={12} w="60%" mt={12} />
            <Skeleton h={12} w="35%" mt={20} />
          </div>
          <div className="requests-decide">
            <Skeleton h={100} />
            <Skeleton h={36} mt={12} />
          </div>
        </Panel>
      ))}
    </div>
  )
}
