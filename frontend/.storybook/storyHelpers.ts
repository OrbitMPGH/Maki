import { createElement, type CSSProperties } from 'react'
import type { Decorator } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { AfterSignIn } from './AfterSignIn'

export type Scope = ReturnType<typeof within>
export type TextMatch = string | RegExp
export type ClickUser = { click: (element: Element) => Promise<void> }

export const withMaxWidth = (maxWidth: number): Decorator => (Story) =>
  createElement('div', { style: { maxWidth } }, createElement(Story))

export const withWidth = (width: number): Decorator => (Story) =>
  createElement('div', { style: { width } }, createElement(Story))

export const withBox = (style: CSSProperties): Decorator => (Story) =>
  createElement('div', { style }, createElement(Story))

export const withAfterSignIn: Decorator = (Story) =>
  createElement(AfterSignIn, null, createElement(Story))

export const route = (pathOrInitial: string, initialEntries?: string[]) => ({
  router: initialEntries ? { path: pathOrInitial, initialEntries } : { initialEntries: [pathOrInitial] },
})

export const phoneViewport = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}

export const bodyOf = (canvasElement?: HTMLElement): Scope =>
  within((canvasElement?.ownerDocument ?? document).body)

export async function seeText(scope: Scope, ...texts: TextMatch[]) {
  let last!: HTMLElement
  for (const t of texts) {
    last = await scope.findByText(t)
    await expect(last).toBeVisible()
  }
  return last
}

export async function seeRole(scope: Scope, role: string, name?: TextMatch) {
  const el = await scope.findByRole(role, name !== undefined ? { name } : undefined)
  await expect(el).toBeVisible()
  return el
}

export async function seeRoles(scope: Scope, role: string, ...names: TextMatch[]) {
  for (const name of names) await seeRole(scope, role, name)
}

export async function clickRole(scope: Scope, user: ClickUser, role: string, name?: TextMatch) {
  const el = await scope.findByRole(role, name !== undefined ? { name } : undefined)
  await user.click(el)
  return el
}

export const clickBtn = (scope: Scope, user: ClickUser, name: TextMatch) => clickRole(scope, user, 'button', name)

export async function clickText(scope: Scope, user: ClickUser, text: TextMatch) {
  const el = await scope.findByText(text)
  await user.click(el)
  return el
}

export async function dialogOf(name?: TextMatch, canvasElement?: HTMLElement): Promise<Scope> {
  return within(await bodyOf(canvasElement).findByRole('dialog', name !== undefined ? { name } : undefined))
}

export async function openDialog(
  scope: Scope,
  user: ClickUser,
  triggerName: TextMatch,
  dialogName?: TextMatch,
  canvasElement?: HTMLElement,
): Promise<Scope> {
  await clickBtn(scope, user, triggerName)
  return dialogOf(dialogName, canvasElement)
}

export async function noText(scope: Scope, ...texts: TextMatch[]) {
  for (const t of texts) await expect(scope.queryByText(t)).toBeNull()
}

export async function noRole(scope: Scope, role: string, name?: TextMatch) {
  await expect(scope.queryByRole(role, name !== undefined ? { name } : undefined)).toBeNull()
}

export const isEnabled = (scope: Scope, role: string, name?: TextMatch) =>
  waitFor(() => expect(scope.getByRole(role, name !== undefined ? { name } : undefined)).toBeEnabled())

export const isDisabled = (scope: Scope, role: string, name?: TextMatch) =>
  waitFor(() => expect(scope.getByRole(role, name !== undefined ? { name } : undefined)).toBeDisabled())

export const isChecked = (scope: Scope, role: string, name?: TextMatch, checked = true) =>
  waitFor(() => {
    const el = scope.getByRole(role, name !== undefined ? { name } : undefined)
    return checked ? expect(el).toBeChecked() : expect(el).not.toBeChecked()
  })

export const calledWith = (spy: unknown, ...args: unknown[]) =>
  waitFor(() => expect(spy).toHaveBeenCalledWith(...args))

export const calledTimes = (spy: unknown, times: number) =>
  waitFor(() => expect(spy).toHaveBeenCalledTimes(times))

export const textPlay = (...texts: TextMatch[]) => async ({ canvas }: { canvas: Scope }) => {
  await seeText(canvas, ...texts)
}

export const rolePlay = (role: string, name?: TextMatch) => async ({ canvas }: { canvas: Scope }) => {
  await seeRole(canvas, role, name)
}
