import { readFileSync } from 'node:fs'
import path from 'node:path'
import type { Plugin } from 'vite'

const PREFIX = '\0maki-icon:'
const MAKE_ID = `${PREFIX}__make__`

const MAKE_SOURCE = `
import { forwardRef } from 'react'
import { jsx } from 'react/jsx-runtime'

export function make(name, regular, bold) {
  const C = forwardRef(({ size = 24, ...rest }, ref) => {
    const named = rest['aria-label'] != null || rest['aria-labelledby'] != null
    return jsx('svg', {
      ref,
      xmlns: 'http://www.w3.org/2000/svg',
      width: size,
      height: size,
      viewBox: '0 0 256 256',
      fill: 'currentColor',
      role: named ? 'img' : undefined,
      'aria-hidden': named ? undefined : true,
      focusable: 'false',
      ...rest,
      children: jsx('path', { d: bold && Number(size) < 14 ? bold : regular }),
    })
  })
  C.displayName = name
  return C
}
`

/**
 * Splits `src/lib/icons.tsx` into one tiny virtual module per icon during production builds.
 * `icons.tsx` stays a single generated file on disk (as `scripts/design-system/build.mjs` and
 * `scripts/frontend/generate-icons.mjs` expect), while Rolldown places each icon only in the
 * chunk(s) that actually import it instead of downloading all 256 icons on boot.
 */
export function splitIcons(): Plugin {
  const iconDefs = new Map<string, { regular: string; bold?: string }>()
  let iconsFile = ''

  return {
    name: 'maki:split-icons',
    apply: 'build',
    enforce: 'pre',
    configResolved(config) {
      iconsFile = path.resolve(config.root, 'src/lib/icons.tsx').replaceAll('\\', '/')
      iconDefs.clear()
      const src = readFileSync(iconsFile, 'utf8')
      for (const m of src.matchAll(
        /export const (Icon\w+)\s*=\s*\/\*#__PURE__\*\/\s*make\('(Icon\w+)',\s*'([^']+)'(?:,\s*'([^']+)')?\)/g,
      )) {
        iconDefs.set(m[1], { regular: m[3], bold: m[4] })
      }
    },
    resolveId: {
      filter: { id: /^\0maki-icon:/ },
      handler(id) {
        if (id === MAKE_ID || id.startsWith(PREFIX)) return id
        return null
      },
    },
    load: {
      filter: { id: /^\0maki-icon:/ },
      handler(id) {
        if (id === MAKE_ID) {
          return { code: MAKE_SOURCE, map: null, moduleSideEffects: false }
        }
        if (id.startsWith(PREFIX)) {
          const name = id.slice(PREFIX.length)
          const def = iconDefs.get(name)
          if (!def) return null
          const args = def.bold
            ? `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}, ${JSON.stringify(def.bold)}`
            : `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}`
          return {
            code: `import { make } from ${JSON.stringify(MAKE_ID)}\nexport const ${name} = /*#__PURE__*/ make(${args})\n`,
            map: null,
            moduleSideEffects: false,
          }
        }
        return null
      },
    },
    transform: {
      filter: { id: /[\\/]src[\\/]lib[\\/]icons\.tsx$/ },
      handler(_code, id) {
        if (id.replaceAll('\\', '/') !== iconsFile || iconDefs.size === 0) return null
        const lines = [...iconDefs.keys()].map(
          (name) => `export { ${name} } from ${JSON.stringify(`${PREFIX}${name}`)}`,
        )
        return {
          code: lines.join('\n') + '\n',
          map: null,
          moduleSideEffects: false,
        }
      },
    },
  }
}
