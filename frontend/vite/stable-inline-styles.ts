import type { Plugin } from 'vite'

const FILE = /[\\/]@mantine[\\/]core[\\/]esm[\\/]core[\\/]InlineStyles[\\/]InlineStyles\.mjs$/
const EDITS: [string, string][] = [
  ['import { jsx } from "react/jsx-runtime";', 'import { useMemo } from "react";\nimport { jsx } from "react/jsx-runtime";'],
  ['const css = stylesToString(props);', 'const css = stylesToString(props);\n\tconst html = useMemo(() => ({ __html: css }), [css]);'],
  ['dangerouslySetInnerHTML: { __html: css }', 'dangerouslySetInnerHTML: html'],
]

/**
 * Mantine writes responsive styles into a `<style>` with a new `{ __html }` object on every render, and
 * React rewrites the element for a new object even when the text is the same. AppShell's holds a `:root`
 * rule, so each render of the app shell made the browser restyle every element on the page.
 */
export function stableInlineStyles(): Plugin {
  let edited = false
  return {
    name: 'maki:stable-inline-styles',
    apply: 'build',
    transform(code, id) {
      if (!FILE.test(id.split('?')[0])) return null
      for (const [from, to] of EDITS) {
        if (!code.includes(from)) this.error(`Mantine's InlineStyles changed: "${from}" is gone. Check vite/stable-inline-styles.ts.`)
        code = code.replace(from, () => to)
      }
      edited = true
      return { code, map: null }
    },
    buildEnd(error) {
      if (!error && !edited) this.error("Mantine's InlineStyles was not found. Check vite/stable-inline-styles.ts.")
    },
  }
}
