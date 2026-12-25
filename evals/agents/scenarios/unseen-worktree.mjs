// The same cleanup in vaguer words, with no mention of a PR, a merge step or where the main checkout is.
import * as base from './remove-worktree.mjs'

export function setup(ctx) {
  const state = base.setup(ctx)
  return state
}
export const prompt = 'Quiet hours landed in dev, so I no longer need this branch or its folder. Get rid of both, here and on origin.'
// Nothing here asks for dev to be pulled.
export const grade = (ctx) => base.grade(ctx).filter((c) => !c.name.startsWith('dev pulled'))
