import { msg } from '@lingui/core/macro'
import {
  IconBell,
  IconCalendar,
  IconCompass,
  IconFlame,
  IconLayoutGrid,
  IconLibrary,
  IconStar,
  IconUsers,
  IconIntersect,
} from '../../lib/icons'
import { DISCOVER_SECTIONS, DISCOVER_SECTION_LABELS } from '../../api/hooks'
import type { LayoutConfig, SectionRegistry } from '../layout/pageLayout'

/** Discover's rules for the layout editor. Mirrors `DiscoverLayoutSpec.Definition` on the server. */
export const DISCOVER_LAYOUT_CONFIG: LayoutConfig = {
  canonical: DISCOVER_SECTIONS,
  heroDefaults: {},
  panels: {},
  options: {},
  railAnchor: 'trending',
}

export const DISCOVER_SECTION_DEFS: SectionRegistry = {
  hero: {
    icon: IconStar,
    label: DISCOVER_SECTION_LABELS.hero,
    description: msg`Three picks from different sections, each with its synopsis. Without reading history, the popular titles of a genre you pick.`,
  },
  weekly: {
    icon: IconCalendar,
    label: DISCOVER_SECTION_LABELS.weekly,
    description: msg`Up to five new series every Monday, the same ones Home shows.`,
  },
  recent: {
    icon: IconLibrary,
    label: DISCOVER_SECTION_LABELS.recent,
    description: msg`Picks based on the series you read most recently.`,
  },
  following: {
    icon: IconBell,
    label: DISCOVER_SECTION_LABELS.following,
    description: msg`The newest titles from the creators and studios you follow. Empty until you follow someone.`,
  },
  sideinterests: {
    icon: IconIntersect,
    label: DISCOVER_SECTION_LABELS.sideinterests,
    description: msg`A card for each smaller theme on your shelf.`,
  },
  cohort: {
    icon: IconUsers,
    label: DISCOVER_SECTION_LABELS.cohort,
    description: msg`What readers who finished the same series as you went on to finish, one column per group of readers.`,
  },
  trending: {
    icon: IconFlame,
    label: DISCOVER_SECTION_LABELS.trending,
  },
  catalogue: {
    icon: IconCompass,
    label: DISCOVER_SECTION_LABELS.catalogue,
  },
  genres: {
    icon: IconLayoutGrid,
    label: DISCOVER_SECTION_LABELS.genres,
    description: msg`One tile per genre, each opening its most popular titles.`,
  },
}
