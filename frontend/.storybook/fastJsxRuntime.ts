// Lightweight React 19 JSX runtime used only by standalone Vitest runs (`vitest.config.ts`).
// Mirrors `react/cjs/react-jsx-runtime.production.js` so `React.act` stays available in dev React
// without capturing `new Error('react-stack-top-frame')` and `console.createTask` on every element.
const REACT_ELEMENT_TYPE = Symbol.for('react.transitional.element')
export const Fragment = Symbol.for('react.fragment')

function createElement(
  type: unknown,
  config: Record<string, unknown>,
  maybeKey?: unknown,
) {
  let key: string | null = null
  if (maybeKey !== undefined) key = '' + maybeKey
  if (config.key !== undefined) key = '' + config.key

  let props: Record<string, unknown>
  if ('key' in config) {
    props = {}
    for (const propName in config) {
      if (propName !== 'key') props[propName] = config[propName]
    }
  } else {
    props = config
  }

  return {
    $$typeof: REACT_ELEMENT_TYPE,
    type,
    key,
    ref: props.ref !== undefined ? props.ref : null,
    props,
  }
}

export const jsx = createElement
export const jsxs = createElement
export const jsxDEV = createElement
