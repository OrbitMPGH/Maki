import { createElement, type CSSProperties } from 'react'
import type { Decorator, Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { AfterSignIn } from './AfterSignIn'

export { expect, fn, waitFor, within, type Decorator, type Meta, type StoryObj }
export type Scope = ReturnType<typeof within>
export type TextMatch = string | RegExp | ((content: string, element: Element | null) => boolean)
export type ClickUser = { click: (element: Element) => Promise<void> }
export const wf = waitFor
export const withMaxWidth = (maxWidth: number): Decorator => (Story) => createElement('div', { style: { maxWidth } }, createElement(Story))
export const withWidth = (width: number): Decorator => (Story) => createElement('div', { style: { width } }, createElement(Story))
export const withBox = (style: CSSProperties): Decorator => (Story) => createElement('div', { style }, createElement(Story))
export const withAfterSignIn: Decorator = (Story) => createElement(AfterSignIn, null, createElement(Story))
export const route = (pathOrInitial: string, initialEntries?: string[]) => ({ router: initialEntries ? { path: pathOrInitial, initialEntries } : { initialEntries: [pathOrInitial] } })
export const phoneViewport = { parameters: { viewport: { defaultViewport: 'mobile1' } }, globals: { viewport: { value: 'mobile1', isRotated: false } } }
export const bodyOf = (canvasElement?: HTMLElement): Scope => within((canvasElement?.ownerDocument ?? document).body)
const byRole = (name?: TextMatch) => (name !== undefined ? { name } : undefined)

export async function seeText(scope: Scope, ...texts: TextMatch[]) {
  let last!: HTMLElement
  for (const t of texts) { last = await scope.findByText(t); await expect(last).toBeVisible() }
  return last
}

export async function seeRole(scope: Scope, role: string, name?: TextMatch) {
  const el = await scope.findByRole(role, byRole(name))
  await expect(el).toBeVisible()
  return el
}

export async function seeRoles(scope: Scope, role: string, ...names: TextMatch[]) { for (const name of names) await seeRole(scope, role, name) }

export async function clickRole(scope: Scope, user: ClickUser, role: string, name?: TextMatch) {
  const el = await scope.findByRole(role, byRole(name))
  await user.click(el)
  return el
}
export const clickBtn = (scope: Scope, user: ClickUser, name: TextMatch) => clickRole(scope, user, 'button', name)

export async function clickText(scope: Scope, user: ClickUser, text: TextMatch) { const el = await scope.findByText(text); await user.click(el); return el }

export async function dialogOf(name?: TextMatch, canvasElement?: HTMLElement): Promise<Scope> {
  return within(await bodyOf(canvasElement).findByRole('dialog', byRole(name)))
}

export async function openDialog(
  scope: Scope,
  user: ClickUser,
  triggerName: TextMatch,
  dialogName?: TextMatch,
  canvasElement?: HTMLElement,
): Promise<Scope> { await clickBtn(scope, user, triggerName); return dialogOf(dialogName, canvasElement) }

export async function noText(scope: Scope, ...texts: TextMatch[]) { for (const t of texts) await expect(scope.queryByText(t)).toBeNull() }

export async function noRole(scope: Scope, role: string, name?: TextMatch) { await expect(scope.queryByRole(role, byRole(name))).toBeNull() }
export const isEnabled = (scope: Scope, role: string, name?: TextMatch) => waitFor(() => expect(scope.getByRole(role, byRole(name))).toBeEnabled())
export const isDisabled = (scope: Scope, role: string, name?: TextMatch) => waitFor(() => expect(scope.getByRole(role, byRole(name))).toBeDisabled())
export const isChecked = (scope: Scope, role: string, name?: TextMatch, checked = true) =>
  waitFor(() => { const el = scope.getByRole(role, byRole(name)); return checked ? expect(el).toBeChecked() : expect(el).not.toBeChecked() })
export const roleAttr = (scope: Scope, role: string, name: TextMatch | undefined, attr: string, value?: string) =>
  waitFor(() => value !== undefined ? expect(scope.getByRole(role, byRole(name))).toHaveAttribute(attr, value) : expect(scope.getByRole(role, byRole(name))).toHaveAttribute(attr))
export const roleVal = (scope: Scope, role: string, name: TextMatch | undefined, value: string | number) =>
  waitFor(() => expect(scope.getByRole(role, byRole(name))).toHaveValue(value))
export const roleCount = (scope: Scope, role: string, name: TextMatch | undefined, n: number) =>
  waitFor(() => expect(scope.getAllByRole(role, byRole(name))).toHaveLength(n))
export const textCount = (scope: Scope, text: TextMatch, n: number) =>
  waitFor(() => expect(scope.getAllByText(text)).toHaveLength(n))
export const goneRole = (scope: Scope, role: string, name?: TextMatch) =>
  waitFor(() => expect(scope.queryByRole(role, byRole(name))).toBeNull())
export const goneText = (scope: Scope, text: TextMatch) =>
  waitFor(() => expect(scope.queryByText(text)).toBeNull())
export const seeAll = (scope: Scope, text: TextMatch) =>
  waitFor(() => expect(scope.getAllByText(text).length).toBeGreaterThan(0))
export const hasFocus = (scope: Scope, role: string, name?: TextMatch) =>
  waitFor(() => expect(scope.getByRole(role, byRole(name))).toHaveFocus())
export const qCount = (el: ParentNode, sel: string, n: number) =>
  waitFor(() => expect(el.querySelectorAll(sel)).toHaveLength(n))
export const qHas = (el: ParentNode, sel: string) =>
  waitFor(() => expect(el.querySelector(sel)).not.toBeNull())
export const qNone = (el: ParentNode, sel: string) =>
  waitFor(() => expect(el.querySelector(sel)).toBeNull())
export const called = (spy: unknown) => waitFor(() => expect(spy).toHaveBeenCalled())
export const calledWith = (spy: unknown, ...args: unknown[]) => waitFor(() => expect(spy).toHaveBeenCalledWith(...args))
export const calledTimes = (spy: unknown, times: number) => waitFor(() => expect(spy).toHaveBeenCalledTimes(times))
export const textPlay = (...texts: TextMatch[]) => async ({ canvas }: { canvas: Scope }) => { await seeText(canvas, ...texts) }
export const rolePlay = (role: string, name?: TextMatch) => async ({ canvas }: { canvas: Scope }) => { await seeRole(canvas, role, name) }
export const mswStory = (msw: unknown, play?: StoryObj['play']): StoryObj => (play ? { parameters: { msw }, play } : { parameters: { msw } })
