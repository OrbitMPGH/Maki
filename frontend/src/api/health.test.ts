import { describe, expect, it } from 'vitest'
import { emptyFilesVerdict } from './health'

const scanned = { files: 9, lastFullScan: { finishedAt: '2026-12-25T00:00:00Z', status: 'completed' } }

describe('emptyFilesVerdict', () => {
  it('is good news when the open findings of the whole library are asked for', () => {
    expect(emptyFilesVerdict(scanned, 'open', false)).toBe('clean')
  })

  it('says nothing about the library under a search, a root or another state', () => {
    expect(emptyFilesVerdict(scanned, 'open', true)).toBe('noMatch')
    expect(emptyFilesVerdict(scanned, 'ignored', false)).toBe('noMatch')
    expect(emptyFilesVerdict(scanned, null, false)).toBe('noMatch')
  })

  it('asks for a scan only when none has seen the library', () => {
    expect(emptyFilesVerdict({ files: 0, lastFullScan: null }, 'open', false)).toBe('neverScanned')
    // Its only folder was offline, so it saw nothing.
    expect(emptyFilesVerdict({ files: 0, lastFullScan: { ...scanned.lastFullScan, status: 'partial' } }, 'open', false)).toBe('neverScanned')
    expect(emptyFilesVerdict({ files: 0, lastFullScan: scanned.lastFullScan }, 'open', false)).toBe('clean')
    // Old scan rows are cleaned up, but their files are still counted.
    expect(emptyFilesVerdict({ files: 9, lastFullScan: null }, 'open', false)).toBe('clean')
  })

  it('claims nothing before the overview is in', () => {
    expect(emptyFilesVerdict(undefined, 'open', false)).toBe('noMatch')
  })
})
