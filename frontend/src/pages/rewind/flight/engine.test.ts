import { expect, it } from 'vitest'
import { Engine } from './engine'

const shelf = { w: 1, h: 1, n: 1 }
const shelves: ConstructorParameters<typeof Engine>[1] = [shelf, shelf, shelf]

/** A WebGL context that answers every call, with `isLost` and `createShader` in the test's hands. */
function fakeCanvas() {
  const state = { lost: false, shader: {} as object | null }
  const gl = new Proxy({} as Record<string, unknown>, {
    get: (_, name) => {
      if (name === 'isContextLost') return () => state.lost
      if (name === 'createShader') return () => state.shader
      if (typeof name === 'string' && /^[A-Z0-9_]+$/.test(name)) return 1
      return () => ({})
    },
  })
  const canvas = document.createElement('canvas')
  canvas.getContext = (() => gl) as unknown as HTMLCanvasElement['getContext']
  return { canvas, state }
}

it('knows that a lost context draws nothing, also before the browser says so', () => {
  const { canvas, state } = fakeCanvas()
  const engine = new Engine(canvas, shelves)
  expect(engine.drawing).toBe(true)
  state.lost = true
  expect(engine.drawing).toBe(false)
})

it('waits for the next restore when the context is lost again while it comes back', () => {
  const { canvas, state } = fakeCanvas()
  const engine = new Engine(canvas, shelves)
  canvas.dispatchEvent(new Event('webglcontextlost'))
  Object.assign(state, { lost: true, shader: null })
  const errors: unknown[] = []
  const caught = (e: ErrorEvent) => {
    e.preventDefault()
    errors.push(e.error)
  }
  window.addEventListener('error', caught)
  canvas.dispatchEvent(new Event('webglcontextrestored'))
  window.removeEventListener('error', caught)
  expect(errors).toEqual([])
  expect(engine.drawing).toBe(false)

  Object.assign(state, { lost: false, shader: {} })
  canvas.dispatchEvent(new Event('webglcontextrestored'))
  expect(engine.drawing).toBe(true)
})

it('still reports a browser that has the context and gives no shader', () => {
  const { canvas, state } = fakeCanvas()
  state.shader = null
  expect(() => new Engine(canvas, shelves)).toThrow('Could not create a shader')
})
