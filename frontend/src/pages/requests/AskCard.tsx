import { useId, useState, type FormEvent } from 'react'
import { Skeleton } from '@mantine/core'
import { Trans, useLingui } from '@lingui/react/macro'
import { useNavigate } from 'react-router-dom'
import {
  useHasLibrary,
  useMetadataSettings,
  useRecommendations,
  useRootFolders,
  useSeriesIdLookup,
  type RecommendationItem,
} from '../../api/hooks'
import { useAskedFor, type SeriesRequest } from '../../api/requests'
import type { CatalogueSeed } from '../../components/CatalogueBrowser'
import { LazyDiscoverDetailModal } from '../../components/discover/LazyDiscoverDetailModal'
import { Panel } from '../../components/ui/Panel'
import { SearchInput } from '../../components/ui/SearchInput'
import { Thumb } from '../../components/ui/Thumb'
import { Tooltip } from '../../components/ui/Tooltip'

const PICKS = 3
/** Enough to still have three once those somebody asked for are out. */
const CANDIDATES = 12

interface PicksProps {
  requests: readonly SeriesRequest[] | undefined
  /** Your requests could not be read, so there is no telling what you already asked for. */
  failed: boolean
}

/** The top of a member's Requests page: a field that searches the catalogue, and three picks to ask for. */
export function AskCard({ requests, failed }: PicksProps) {
  const { t } = useLingui()
  const navigate = useNavigate()
  const titleId = useId()
  const [text, setText] = useState('')

  const search = (e: FormEvent) => {
    e.preventDefault()
    const query = text.trim()
    const catalogueSeed: CatalogueSeed = { sort: 'popular', filters: {}, query }
    navigate('/add', query ? { state: { catalogueSeed } } : undefined)
  }

  return (
    <Panel p="md" className="request-ask">
      <form role="search" className="request-ask-form" aria-labelledby={titleId} onSubmit={search}>
        <h2 id={titleId} className="request-ask-title">
          <Trans>What would you like to read?</Trans>
        </h2>
        <SearchInput
          size="md"
          aria-labelledby={titleId}
          placeholder={t`Search by title, by feel, or paste a link`}
          value={text}
          onChange={(e) => setText(e.currentTarget.value)}
          onClear={() => setText('')}
        />
      </form>
      <Picks requests={requests} failed={failed} />
    </Panel>
  )
}

/** The first of Discover's own picks that are not here and that nobody is waiting for. */
function Picks({ requests, failed }: PicksProps) {
  const { t } = useLingui()
  const { data: metadata } = useMetadataSettings()
  const { data: hasLibrary } = useHasLibrary()
  const { data: rootFolders } = useRootFolders()
  const seriesIdFor = useSeriesIdLookup()
  const enabled = Boolean(metadata?.dumpPresent) && hasLibrary === true && !failed
  // The empty request is Discover's default one, so this shares its cache there and on the server.
  const picks = useRecommendations({}, enabled)
  const [open, setOpen] = useState<RecommendationItem | null>(null)

  const mine = new Set(requests?.map((r) => r.metadataProviderId))
  const candidates = (picks.data?.pages ?? [])
    .flatMap((page) => page?.similar ?? [])
    .filter((item) => seriesIdFor(item) === null && !mine.has(item.providerId))
    .slice(0, CANDIDATES)
  const asked = useAskedFor(candidates.map((item) => item.providerId))
  const loading = picks.isLoading || asked.isLoading || requests === undefined
  const shown = loading || failed ? [] : candidates.filter((item) => !asked.data?.[item.providerId]).slice(0, PICKS)

  return (
    <>
      {enabled && loading ? (
        <div className="request-picks" aria-hidden>
          {Array.from({ length: PICKS }, (_, i) => (
            <Skeleton key={i} w={56} h={84} radius="var(--radius-thumb)" />
          ))}
        </div>
      ) : shown.length > 0 ? (
        <div className="request-picks mv-fade" role="group" aria-label={t`Picked for you`}>
          {shown.map((item) => (
            <Tooltip key={item.providerId} label={item.title}>
              <button type="button" className="request-pick" aria-label={item.title} onClick={() => setOpen(item)}>
                <Thumb src={item.thumbUrl ?? item.coverUrl} thumbHash={item.thumbHash} size="lg" width={56} />
              </button>
            </Tooltip>
          ))}
          <span className="request-picks-label" aria-hidden>
            <Trans>Picked for you</Trans>
          </span>
        </div>
      ) : null}
      <LazyDiscoverDetailModal
        item={open}
        inLibrarySeriesId={open ? seriesIdFor(open) : null}
        rootFolders={rootFolders}
        feedbackContext={{ surface: 'recommended' }}
        onClose={() => setOpen(null)}
      />
    </>
  )
}
