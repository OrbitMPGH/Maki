import { msg } from '@lingui/core/macro'
import {
  IconBell,
  IconCalendar,
  IconBookmarks,
  IconDeviceTv,
  IconFlame,
  IconPlayerPlay,
  IconPlayerTrackNext,
  IconCompass,
} from '../../lib/icons'
import {
  HOME_HERO_DEFAULTS,
  HOME_SECTIONS,
  HOME_SECTION_LABELS,
  HOME_SECTION_OPTIONS,
} from '../../api/hooks'
import type { LayoutConfig, SectionRegistry } from '../layout/pageLayout'

/** Home's rules for the layout editor. Mirrors `HomeLayoutSpec.Definition` on the server. */
export const HOME_LAYOUT_CONFIG: LayoutConfig = {
  canonical: HOME_SECTIONS,
  heroDefaults: HOME_HERO_DEFAULTS,
  panels: {},
  options: HOME_SECTION_OPTIONS,
  railAnchor: null,
}

export const HOME_SECTION_DEFS: SectionRegistry = {
  continue: {
    icon: IconPlayerPlay,
    label: HOME_SECTION_LABELS.continue,
    description: msg`Series you read most recently.`,
    hero: true,
    options: [
      {
        key: 'glance',
        label: msg`Your last five weeks`,
        description: msg`The days you read, your streak, chapters and time read, as a card in the hero.`,
      },
      {
        key: 'nextUpBeside',
        label: msg`Next up`,
        hero: true,
        icon: IconPlayerTrackNext,
        choices: [msg`Under the hero`, msg`Beside it`],
      },
    ],
  },
  fromanime: {
    icon: IconDeviceTv,
    label: HOME_SECTION_LABELS.fromanime,
    description: msg`Series whose anime you finished, starting after the last adapted chapter.`,
  },
  recent: {
    icon: IconBookmarks,
    label: HOME_SECTION_LABELS.recent,
  },
  weekly: {
    icon: IconCalendar,
    label: HOME_SECTION_LABELS.weekly,
    description: msg`Up to five new series every Monday, the same ones Discover shows.`,
  },
  following: {
    icon: IconBell,
    label: HOME_SECTION_LABELS.following,
    description: msg`The newest titles from the creators and studios you follow. Empty until you follow someone.`,
  },
  recommended: {
    icon: IconCompass,
    label: HOME_SECTION_LABELS.recommended,
    description: msg`Picks from the recommender, based on your whole library.`,
  },
  popular: {
    icon: IconFlame,
    label: HOME_SECTION_LABELS.popular,
  },
}
