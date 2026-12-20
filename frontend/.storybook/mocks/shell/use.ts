import type { HttpHandler } from 'msw'

interface MswContext { msw: { use: (...handlers: HttpHandler[]) => void } }

export function layerHandlers(factory: () => HttpHandler[]) {
  return (context: unknown) => {
    ;(context as MswContext).msw.use(...factory())
  }
}
