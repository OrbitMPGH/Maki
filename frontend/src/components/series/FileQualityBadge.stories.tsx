import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect } from 'storybook/test'
import { fileQuality } from '../../../.storybook/mocks/series'
import { noText, seeText } from '../../../.storybook/storyHelpers'
import { FileQualityBadge } from './FileQualityBadge'

const meta = { component: FileQualityBadge, tags: ['ai-generated'], args: { quality: fileQuality(1) } } satisfies Meta<typeof FileQualityBadge>
export default meta
type Story = StoryObj<typeof meta>

const q = (id: number, patch?: Parameters<typeof fileQuality>[1], play?: Story['play']): Story => ({ args: { quality: fileQuality(id, patch) }, ...(play ? { play } : {}) })

export const Scanlator = q(1, { cutoffMet: true }, async ({ canvas }) => { await seeText(canvas, /Scanlator/); await noText(canvas, /Below the series' upgrade cutoff/) })
export const Official = q(2, { tier: 'official', group: null, score: 91, cutoffMet: true, imageFormat: 'webp', medianWidth: 1600 })
export const Volume = q(3, { tier: 'volume', group: null, score: 120, cutoffMet: true, medianWidth: 2000 })
export const Aggregator = q(4, { tier: 'aggregator', group: null, score: 31, medianWidth: 800, imageFormat: 'png' })
export const BelowCutoff = q(5, { cutoffMet: false, score: 40 }, async ({ canvas }) => { await expect(await canvas.findByText(/Below the series' upgrade cutoff/)).toBeInTheDocument() })
export const Protected = q(6, { trusted: true, cutoffMet: true })
export const Unmeasured = q(7, { tier: 'scanlator', measured: false, medianWidth: null, pageCount: null, score: null, cutoffMet: null })
export const NothingToShow = q(8, { tier: 'unknown', measured: false }, async ({ canvasElement }) => { await expect(canvasElement.querySelector('#storybook-root')?.children.length ?? 0).toBe(0) })
