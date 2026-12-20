import { readFileSync } from 'node:fs'
import path from 'node:path'
import type { Plugin } from 'vite'

const PREFIX = '\0maki-icon:'
const MAKE_ID = `${PREFIX}__make__`
const MAKE_SOURCE = `
import { forwardRef } from 'react'
import { jsx } from 'react/jsx-runtime'

export function make(name, regular, bold) {
  const C = forwardRef(({ size = 16, ...rest }, ref) => {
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

function readSvgPath(assetsDir: string, file: string, weight: string): string {
  const svg = readFileSync(path.join(assetsDir, weight, weight === 'regular' ? `${file}.svg` : `${file}-${weight}.svg`), 'utf8')
  const m = svg.match(/<path d="([^"]+)"\/>/)
  if (!m) throw new Error(`@phosphor-icons/core: missing path in ${file}-${weight}.svg`)
  return m[1]
}

export function splitIcons(): Plugin {
  const iconDefs = new Map<string, { regular: string; bold?: string }>()
  let iconsFile = ''
  let isBuild = false
  return {
    name: 'maki:split-icons',
    enforce: 'pre',
    configResolved(config) {
      isBuild = config.command === 'build'
      iconsFile = path.resolve(config.root, 'src/lib/icons.tsx').replaceAll('\\', '/')
      const assetsDir = path.resolve(config.root, 'node_modules/@phosphor-icons/core/assets')
      iconDefs.clear()
      const src = readFileSync(iconsFile, 'utf8')
      for (const m of src.matchAll(
        /export const (Icon\w+)\s*=\s*make\('([^']+)'(?:,\s*(1))?\)/g,
      )) {
        const [file, fixed] = m[2].split(':')
        iconDefs.set(m[1], { regular: readSvgPath(assetsDir, file, fixed ?? 'regular'), bold: m[3] ? readSvgPath(assetsDir, file, 'bold') : undefined })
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
        if (id === MAKE_ID) { return { code: MAKE_SOURCE, map: null, moduleSideEffects: false } }
        if (id.startsWith(PREFIX)) {
          const name = id.slice(PREFIX.length)
          const def = iconDefs.get(name)
          if (!def) return null
          const args = def.bold ? `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}, ${JSON.stringify(def.bold)}` : `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}`
          return { code: `import { make } from ${JSON.stringify(MAKE_ID)}\nexport const ${name} = /*#__PURE__*/ make(${args})\n`, map: null, moduleSideEffects: false }
        }
        return null
      },
    },
    transform: {
      filter: { id: /[\\/]src[\\/]lib[\\/]icons\.tsx$/ },
      handler(_code, id) {
        if (id.replaceAll('\\', '/') !== iconsFile || iconDefs.size === 0) return null
        if (isBuild) {
          const lines = [...iconDefs.keys()].map((name) => `export { ${name} } from ${JSON.stringify(`${PREFIX}${name}`)}`)
          return { code: lines.join('\n') + '\n', map: null, moduleSideEffects: false }
        }
        const lines = [...iconDefs.entries()].map(([name, def]) => {
          const args = def.bold ? `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}, ${JSON.stringify(def.bold)}` : `${JSON.stringify(name)}, ${JSON.stringify(def.regular)}`
          return `export const ${name} = /*#__PURE__*/ make(${args})`
        })
        return { code: `${MAKE_SOURCE}\n${lines.join('\n')}\n`, map: null, moduleSideEffects: false }
      },
    },
  }
}
