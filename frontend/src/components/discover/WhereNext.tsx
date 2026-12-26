import '../../styles/where-next.css'
import { forwardRef, useEffect, useMemo, useRef } from 'react'
import { Button } from '@mantine/core'
import { useLingui } from '@lingui/react/macro'
import { IconArrowsShuffle, IconRoute, type Icon } from '../../lib/icons'
import type { RecommendationItem } from '../../api/hooks'
import { HOP_LENSES, type HopLens, type RabbitHole } from '../../api/rabbitHole'
import { WHERE_NEXT_SOURCE } from '../../api/shortlist'
import { EngineCard } from '../ui/DiscoverRail'
import { Rail } from '../ui/Rail'
import { RailSkeleton } from '../ui/RailSkeleton'
import { SectionHeader } from '../ui/SectionHeader'
import { TagChip } from '../ui/TagChip'
import { DiceIcon } from '../LuckyButton'
import { prefersReducedMotion, useDiceTumble } from '../../lib/lucky'
import { CINEMATIC, pacedMs } from '../../lib/motion'
import { LENS_GLYPH, lensCaption, lensChipLabel } from './hopLens'

/** What the lens chips can be set to: one source, or the mixed row. */
export type LensChoice = HopLens | 'mixed'

interface Shown {
  lens: HopLens
  item: RecommendationItem
}

/**
 * The end of the modal: series to hop to from this one, each saying where it came from. Mixed
 * draws one slot from each source in turn; a lens narrows the row to one source and stays chosen
 * across hops while the next stop has anything for it.
 */
export const WhereNext = forwardRef<
  HTMLElement,
  {
    data: RabbitHole | undefined
    loading: boolean
    /** The answer on screen is the previous stop's, kept while this one loads: nothing can be picked. */
    stale: boolean
    /** Not asked for yet (the section is still far below): a skeleton holds its place. */
    pending: boolean
    /** The stop the picks are for. A Surprise hop still rolling for another stop is dropped. */
    stopId: string | null
    lens: LensChoice
    onLens: (lens: LensChoice) => void
    onHop: (item: RecommendationItem, lens: HopLens) => void
    seriesIdFor: (item: RecommendationItem) => number | null
  }
>(function WhereNext({ data, loading, stale, pending, stopId, lens, onLens, onHop, seriesIdFor }, ref) {
  const { t, i18n } = useLingui()
  const { scope: diceScope, tumble } = useDiceTumble()
  const lanes = useMemo(() => new Map((data?.lanes ?? []).map((l) => [l.lens, l.items])), [data])
  const active: LensChoice = lens !== 'mixed' && lanes.has(lens) ? lens : 'mixed'
  const shown: Shown[] =
    active === 'mixed'
      ? (data?.mixed ?? [])
      : (lanes.get(active) ?? []).map((item) => ({ lens: active, item }))

  // Each card is told its own reason, so the memoized card gets a stable object per lens.
  const whyFor = useMemo(() => {
    const map = new Map<HopLens, { Glyph: Icon; text: string }>()
    for (const l of HOP_LENSES) map.set(l, { Glyph: LENS_GLYPH[l], text: lensCaption(l) })
    return map
    // lensCaption reads the active catalogue, so a language switch has to rebuild the captions.
  }, [i18n.locale])

  // One roll at a time, and none carried over to another stop or past the modal closing.
  const rolling = useRef(false)
  const rollTimer = useRef<number | undefined>(undefined)
  useEffect(() => {
    window.clearTimeout(rollTimer.current)
    rolling.current = false
  }, [stopId])
  useEffect(() => () => window.clearTimeout(rollTimer.current), [])

  if (!pending && !loading && (!data || data.lanes.length === 0)) return null

  // A pick from outside the row on screen, so the dice is a jump rather than a choice among the
  // covers already visible. Falls back to the row when every lane is showing in it.
  const surprise = () => {
    if (!data || stale || rolling.current) return
    const visible = new Set(shown.map((s) => s.item.providerId))
    const pool = data.lanes.flatMap((l) => l.items.map((item) => ({ lens: l.lens, item })))
    const outside = pool.filter((p) => !visible.has(p.item.providerId))
    const from = outside.length > 0 ? outside : pool
    if (from.length === 0) return
    const pick = from[Math.floor(Math.random() * from.length)]
    if (prefersReducedMotion()) {
      onHop(pick.item, pick.lens)
      return
    }
    rolling.current = true
    void tumble()
    rollTimer.current = window.setTimeout(() => {
      rolling.current = false
      onHop(pick.item, pick.lens)
    }, pacedMs(CINEMATIC.dice))
  }

  return (
    <section className="where-next" ref={ref} aria-label={t`Where next`}>
      <SectionHeader
        icon={IconRoute}
        title={t`Where next`}
        action={
          data && data.lanes.length > 0 ? (
            <Button
              size="xs"
              variant="default"
              leftSection={<DiceIcon spinRef={diceScope} size={14} />}
              disabled={stale}
              onClick={surprise}
            >
              {t`Surprise hop`}
            </Button>
          ) : undefined
        }
      />
      {data && data.lanes.length > 0 ? (
        <>
          <div className="where-next-lenses" role="group" aria-label={t`Where the picks come from`}>
            <TagChip className="where-next-lens" active={active === 'mixed'} onClick={() => onLens('mixed')}>
              <IconArrowsShuffle size={13} />
              {t`Mixed`}
            </TagChip>
            {data.lanes.map((lane) => {
              const Glyph = LENS_GLYPH[lane.lens]
              return (
                <TagChip
                  key={lane.lens}
                  className="where-next-lens"
                  active={active === lane.lens}
                  onClick={() => onLens(lane.lens)}
                >
                  <Glyph size={13} />
                  {lensChipLabel(lane.lens, data.author)}
                </TagChip>
              )
            })}
          </div>
          <Rail
            engine
            className="where-next-rail"
            data-loading={loading || stale || undefined}
            aria-busy={stale || undefined}
            inert={stale}
          >
            {shown.map(({ lens: from, item }) => (
              <div key={item.providerId} className="discover-rail-item" data-reflow={`title:${item.providerId}`}>
                <EngineCard
                  item={item}
                  inLibrarySeriesId={seriesIdFor(item)}
                  onOpen={(picked) => onHop(picked, from)}
                  savedFrom={WHERE_NEXT_SOURCE}
                  why={whyFor.get(from)}
                />
              </div>
            ))}
          </Rail>
        </>
      ) : (
        <RailSkeleton engine count={7} flush />
      )}
    </section>
  )
})
