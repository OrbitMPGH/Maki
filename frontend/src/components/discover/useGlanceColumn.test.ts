import { describe, expect, it } from 'vitest'
import { shorterColumn } from './useGlanceColumn'

const glance = { main: 420, aside: 640 }

describe('shorterColumn', () => {
  it('goes under the tags when the reviews already run longer', () => {
    expect(shorterColumn(470, 780, glance, 20)).toBe('main')
  })

  it('stays under the reviews when the tags run longer', () => {
    expect(shorterColumn(1400, 500, glance, 20)).toBe('aside')
  })

  it('weighs the panel at the width it would have', () => {
    expect(shorterColumn(600, 500, glance, 20)).toBe('main')
    expect(shorterColumn(600, 500, { main: 640, aside: 640 }, 20)).toBe('aside')
  })

  it('stays beside when it would not make the window shorter', () => {
    expect(shorterColumn(600, 600, { main: 400, aside: 400 }, 20)).toBe('aside')
  })

  it('never leaves the side column empty', () => {
    expect(shorterColumn(100, 0, glance, 20)).toBe('aside')
  })
})
