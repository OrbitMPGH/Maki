import { describe, expect, it } from 'vitest'
import { queueDownloading } from './queue'

const summary = { active: 5, awaitingImport: 0, failed: 0 }

describe('queueDownloading', () => {
  it('leaves out the rows still waiting their turn', () => {
    expect(queueDownloading({ ...summary, queued: 3 })).toBe(2)
    expect(queueDownloading({ ...summary, queued: 5 })).toBe(0)
  })

  it('counts everything for a server that does not send queued', () => {
    expect(queueDownloading(summary)).toBe(5)
    expect(queueDownloading(undefined)).toBe(0)
  })

  it('never goes below zero while a removal is only half counted', () => {
    expect(queueDownloading({ ...summary, active: 2, queued: 3 })).toBe(0)
  })
})
