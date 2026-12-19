import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { failApi } from '../../../.storybook/mocks/api'
import { settingsMsw } from '../../../.storybook/mocks/settings'
import {
  bodyOf, clickBtn, clickRole, isDisabled, isEnabled, noText, seeText, withMaxWidth, type Scope,
} from '../../../.storybook/storyHelpers'
import { IndexerForm } from './IndexerForm'

const meta = {
  component: IndexerForm,
  tags: ['ai-generated'],
  parameters: { layout: 'padded', msw: settingsMsw() },
  decorators: [withMaxWidth(900)],
} satisfies Meta<typeof IndexerForm>

export default meta
type Story = StoryObj<typeof meta>

const urlReady = async (c: Scope) => {
  const url = await c.findByRole('textbox', { name: 'URL' })
  await waitFor(() => expect(url).toHaveValue('http://192.168.1.20:9696'))
  return url
}

export const Saved: Story = { play: async ({ canvas }) => { await urlReady(canvas); await isDisabled(canvas, 'button', 'Save') } }
export const EditEnablesSave: Story = {
  play: async ({ canvas, userEvent }) => {
    await userEvent.type(await urlReady(canvas), '/prowlarr')
    await seeText(canvas, 'Unsaved changes')
    await isEnabled(canvas, 'button', 'Save')
  },
}
export const SwitchToJackett: Story = {
  play: async ({ canvas, userEvent }) => {
    const url = await urlReady(canvas)
    await userEvent.click(await canvas.findByLabelText('Indexer', { selector: 'input' }))
    await clickRole(bodyOf(), userEvent, 'option', 'Jackett')
    await waitFor(() => expect(url).toHaveValue(''))
    await isEnabled(canvas, 'button', 'Save')
  },
}
export const TestConnection: Story = {
  play: async ({ canvas, userEvent }) => {
    await urlReady(canvas)
    await clickBtn(canvas, userEvent, 'Test')
    await seeText(bodyOf(), 'Prowlarr is reachable')
  },
}
export const TestFails: Story = {
  parameters: { msw: settingsMsw(failApi('post', '/settings/indexer/test', 502, 'Prowlarr refused the API key.')) },
  play: async ({ canvas, userEvent }) => {
    await urlReady(canvas)
    await clickBtn(canvas, userEvent, 'Test')
    await isEnabled(canvas, 'button', 'Test')
    await noText(bodyOf(), 'Prowlarr is reachable')
  },
}
