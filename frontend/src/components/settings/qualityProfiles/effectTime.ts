import { plural } from '@lingui/core/macro'

/** How long `files` take at `perNight` files a night: "3 nights", "10 weeks", "5 months". */
export function effectTime(files: number, perNight: number): string {
  const nights = Math.ceil(files / perNight)
  if (nights < 14) return plural(nights, { one: '# night', other: '# nights' })
  if (nights < 90) return plural(Math.round(nights / 7), { one: '# week', other: '# weeks' })
  return plural(Math.round(nights / 30), { one: '# month', other: '# months' })
}
