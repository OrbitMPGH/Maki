import { type DiscoverRail } from '../../api/hooks'
import { type CatalogueSeed } from '../../components/CatalogueBrowser'
import { CUSTOM_RAIL_PREFIX } from '../../api/customRails'
import { FOLLOWING_RAIL_KEY } from '../../api/following'

/**
 * The catalogue feeds whose Show all is the Add page: each is a sort, plus the rail's own type or
 * genre. Null keeps the modal: Trending has no sort to match, and the personalised, cohort,
 * following and custom rails page endpoints of their own.
 */
export function catalogueSeedFor(rail: DiscoverRail): CatalogueSeed | null {
  if (rail.seedIds?.length || rail.key.startsWith(CUSTOM_RAIL_PREFIX) || rail.key === FOLLOWING_RAIL_KEY) return null
  switch (rail.feed) {
    case 'Popular':
      return { sort: 'popular', filters: {} }
    case 'TopRated':
      return { sort: 'rating', filters: {} }
    case 'New':
      return { sort: 'newest', filters: {} }
    case 'PopularManhwa':
      return { sort: 'popular', filters: { types: ['manhwa'] } }
    case 'PopularManhua':
      return { sort: 'popular', filters: { types: ['manhua'] } }
    case 'GenreSpotlight':
      return rail.genre ? { sort: 'popular', filters: { genres: [rail.genre] } } : null
    default:
      return null
  }
}
