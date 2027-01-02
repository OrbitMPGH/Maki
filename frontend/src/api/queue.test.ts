import { beforeAll, describe, expect, it } from 'vitest'
import { i18n } from '@lingui/core'
import { queueDownloading, queueInPlaceOfText, queueRangesText, queueRunText } from './queue'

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

describe('queueRunText', () => {
  beforeAll(() => i18n.loadAndActivate({ locale: 'en', messages: {} }))

  const run = { ranges: [], moreRanges: 0, chapters: 0, chapterTitle: null, releases: 0, releaseTitle: null }

  it('folds ranges into one label and says when some are left out', () => {
    expect(queueRangesText([{ from: 42, to: 129 }], 0)).toBe('Ch. 42–129')
    expect(queueRangesText([{ from: 1, to: 4 }, { from: 7, to: 7 }, { from: 9.5, to: 9.5 }], 2)).toBe('Ch. 1–4, 7, 9.5 and more')
    expect(queueRangesText([], 0)).toBeNull()
  })

  it('names the volumes that come in place of chapters', () => {
    const chapters = { ...run, ranges: [{ from: 1, to: 6 }], chapters: 6 }
    expect(queueRunText({ ...chapters, volumes: [{ from: 5, to: 5 }] })).toBe('Vol. 5')
    expect(queueRunText({ ...chapters, volumes: [{ from: 1, to: 3 }, { from: 5, to: 5 }] })).toBe('Vol. 1–3, 5')
    expect(queueRunText({ ...chapters, volumes: [] })).toBe('Ch. 1–6')
    expect(queueInPlaceOfText(6)).toBe('In place of 6 chapters')
    expect(queueInPlaceOfText(0)).toBeNull()
  })

  it('names what has no number', () => {
    expect(queueRunText({ ...run, chapters: 1, chapterTitle: 'Epilogue' })).toBe('Epilogue')
    expect(queueRunText({ ...run, chapters: 1 })).toBe('One-shot')
    expect(queueRunText({ ...run, releases: 1, releaseTitle: 'Vol. 3 [Digital]' })).toBe('Vol. 3 [Digital]')
    expect(queueRunText({ ...run, releases: 2 })).toBe('2 releases')
  })
})
