import { useMemo, useState } from 'react'
import { useLocation, useNavigate } from 'react-router-dom'
import { useSeries } from '../../api/hooks'
import { LuckyButton } from '../../components/LuckyButton'
import { isUnfinished } from '../../lib/lucky'
import { activeSeries } from '../../lib/series'

/** Arrived by a dice roll: a pill offers another. */
export function useLucky(seriesId: number) {
  const navigate = useNavigate()
  // Arrived by a dice roll: offer another. Local state so a tab switch, which drops router state,
  // does not take the pill with it.
  const location = useLocation()
  const arrivedLucky = Boolean((location.state as { lucky?: boolean } | null)?.lucky)
  const [lucky, setLucky] = useState(arrivedLucky)
  const { data: library } = useSeries(lucky)
  const luckyPool = useMemo(
    () =>
      activeSeries(library ?? [])
        .filter((s) => s.id !== seriesId && isUnfinished(s))
        .map((s) => ({ key: String(s.id), title: s.displayTitle, coverUrl: s.coverUrl })),
    [library, seriesId],
  )
  const luckyPill = lucky ? (
    <LuckyButton
      variant="pill"
      candidates={luckyPool}
      onPick={(next) => {
        navigate(`/series/${next}`, { state: { lucky: true }, replace: true })
      }}
      onDismiss={() => {
        setLucky(false)
        navigate({ pathname: location.pathname, search: location.search }, { replace: true, state: null })
      }}
    />
  ) : null
  return { lucky, luckyPill }
}
