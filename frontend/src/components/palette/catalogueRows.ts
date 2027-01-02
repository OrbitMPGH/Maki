import { useMemo } from 'react'
import { useDebouncedValue } from '@mantine/hooks'
import { t } from '@lingui/core/macro'
import { useDiscoverSearch, useMetadataSettings, type RecommendationItem } from '../../api/hooks'
import type { SeriesDto } from '../../api/types'
import { useConnectivity } from '../../lib/connectivity'
import type { Row } from './rows'

/** The catalogue is asked this long after the last letter. */
const ASK_AFTER = 250
const MIN_LETTERS = 3
const MOST_ANSWERS = 5

const LINK = /^(?:https?:\/\/\S+|[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,}\/\S+)$/i

export interface CatalogueAnswers {
  /** `off`: it isn't asked. `waiting`: one quiet row holds the place. */
  phase: 'off' | 'waiting' | 'done'
  items: RecommendationItem[]
  /** The words it was asked for. */
  query: string
}

/**
 * What the catalogue has for words the library doesn't know. A link is looked up at once, as Add series does.
 * `name` is what is left without a chapter number, and is asked for when nothing is called what was typed.
 */
export function useCatalogueAnswers(typed: string, name: string, wanted: boolean): CatalogueAnswers {
  const [rested] = useDebouncedValue(typed, ASK_AFTER)
  const offline = useConnectivity() === 'offline'
  const present = useMetadataSettings().data?.dumpPresent === true
  const link = LINK.test(typed)
  const asks = wanted && present && !offline && (link || typed.length >= MIN_LETTERS)
  const ready = asks && (link || rested === typed)
  const request = useMemo(
    // Two or three may be in the library already and shown above, so a few more than there is room for.
    () => (ready ? { query: typed, limit: MOST_ANSWERS + 3, engine: 'title' as const } : null),
    [ready, typed],
  )
  const { data, isError } = useDiscoverSearch(request, true, MIN_LETTERS)
  const byName = data?.items.length === 0 && name.length >= MIN_LETTERS && name !== typed
  const named = useDiscoverSearch(
    useMemo(() => (request && byName ? { ...request, query: name } : null), [request, byName, name]),
    true,
    MIN_LETTERS,
  )
  return useMemo(() => {
    if (!asks) return { phase: 'off', items: [], query: typed }
    if (isError || (byName && named.isError)) return { phase: 'done', items: [], query: typed }
    const answer = byName ? named.data : data
    if (!ready || !answer) return { phase: 'waiting', items: [], query: typed }
    return { phase: 'done', items: answer.items, query: byName && answer.items.length > 0 ? name : typed }
  }, [asks, ready, typed, name, data, isError, byName, named.data, named.isError])
}

/** The first answer takes the place, and the key, of the row that waited for it: the choice stays where it is. */
const FIRST_ANSWER = 'catalogue-first'

export function catalogueRows(
  { phase, items }: CatalogueAnswers,
  ownedBy: ReadonlyMap<string, SeriesDto>,
  /** Series that stand above already. */
  shown: ReadonlySet<number>,
  open: (item: RecommendationItem) => void,
  wait: () => void,
): Row[] {
  if (phase === 'off') return []
  if (phase === 'waiting') {
    return [
      {
        look: 'waiting',
        key: FIRST_ANSWER,
        section: 'catalogue',
        parts: [{ id: 'open', label: t`Searching the catalogue`, does: 'open', press: { act: wait } }],
      },
    ]
  }
  return items
    .filter((item) => !shown.has(ownedBy.get(item.providerId)?.id ?? -1))
    .slice(0, MOST_ANSWERS)
    .map((item, i) => {
      const owned = ownedBy.get(item.providerId)
      return {
        look: 'catalogue',
        key: i === 0 ? FIRST_ANSWER : `catalogue-${item.providerId}`,
        section: 'catalogue',
        item,
        owned: owned !== undefined,
        parts: [
          {
            id: 'open',
            label: item.title,
            does: 'open',
            press: owned ? { to: `/series/${owned.id}` } : { act: () => open(item) },
          },
        ],
      }
    })
}
