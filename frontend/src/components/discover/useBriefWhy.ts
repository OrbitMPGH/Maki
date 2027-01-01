import { useMemo } from 'react'
import { t as now } from '@lingui/core/macro'
import { useLingui } from '@lingui/react/macro'
import { IconAffiliate, IconHeartFilled, type Icon } from '../../lib/icons'
import type { RecommendationItem } from '../../api/hooks'
import { STORY_RELATIONS, type StoryRelation } from '../../api/seriesStory'
import { useLabel } from '../../i18n-context'
import { LENS_GLYPH, lensCaption } from './hopLens'

type Why = { Glyph: Icon; text: string }

/**
 * Why a title is here, in two words: the pressed series over it already names the reason, so "Feels like X"
 * on every card would say it again. One object per wording, so the cards' memo holds.
 */
export function useBriefWhy(): (item: RecommendationItem) => Why {
  const label = useLabel()
  const { i18n } = useLingui()
  return useMemo(() => {
    const known = new Map<string, Why>()
    const why = (Glyph: Icon, text: string) => {
      const kept = known.get(text) ?? { Glyph, text }
      known.set(text, kept)
      return kept
    }
    void i18n.locale
    return (item) => {
      const relation = STORY_RELATIONS[item.relationKind as StoryRelation]
      if (relation) return why(IconAffiliate, label(relation))
      if (item.becauseOfTitle) return why(LENS_GLYPH.feel, lensCaption('feel'))
      if (item.authorMatch) return why(LENS_GLYPH.author, lensCaption('author'))
      if (item.coRead) return why(LENS_GLYPH.finished, lensCaption('finished'))
      if (item.coRecommended) return why(LENS_GLYPH.votes, lensCaption('votes'))
      if (item.tasteMatch) return why(IconHeartFilled, now`Close to your taste`)
      return why(LENS_GLYPH.feel, lensCaption('feel'))
    }
  }, [label, i18n.locale])
}
