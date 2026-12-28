import type { PageId } from './pages'
import { pagesOf } from './pages'
import type { Scene, StopDef } from './scene'
import { dialStop, hoursStop } from './scenes/clock'
import { datesStop } from './scenes/dates'
import { daysStop } from './scenes/days'
import { fellStop } from './scenes/fell'
import { genreStop } from './scenes/genre'
import { guessStop, picksOf } from './scenes/guess'
import { keepStop } from './scenes/keep'
import { monthStops, openStop } from './scenes/months'
import { raceStop } from './scenes/race'
import { scoresStop } from './scenes/scores'
import { timeStop } from './scenes/time'
import { towerStop } from './scenes/tower'
import { typeStop } from './scenes/type'
import { winStop } from './scenes/win'
import { byeStop, helloStop, preStop } from './scenes/year'

/** Pages that are all picture, so nothing is left of them without WebGL. */
const ALL_PICTURE = new Set<PageId>(['dial', 'hours', 'guess', 'fell', 'dates', 'keep'])

/** Every page of this year in order. The first one is not a page: it is the wall as Home shows it. */
export function stopsOf(sc: Scene): StopDef[] {
  const months = new Map(monthStops(sc).map((s) => [s.id, s]))
  const month = (id: PageId) => () => months.get(id)
  const make: Record<PageId, (sc: Scene) => StopDef | undefined> = {
    hello: helloStop,
    open: openStop,
    first: month('first'),
    quiet: month('quiet'),
    busy: month('busy'),
    genre: genreStop,
    time: timeStop,
    dial: dialStop,
    hours: hoursStop,
    days: daysStop,
    tower: towerStop,
    guess: guessStop,
    race: raceStop,
    win: winStop,
    fell: fellStop,
    scores: scoresStop,
    dates: datesStop,
    type: typeStop,
    keep: keepStop,
    bye: byeStop,
  }
  const pages = pagesOf(sc.year).filter((id) => !sc.eng.plain || !ALL_PICTURE.has(id))
  sc.picks = pages.includes('guess') ? picksOf(sc.year) : []
  sc.tower = pages.includes('tower') && !sc.picks.length
  return [preStop(sc), ...pages.flatMap((id) => make[id](sc) ?? [])]
}
