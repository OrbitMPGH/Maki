// Bundles every story and the preview into one static page for run.ts. Runs in its own process so the bundler's
// memory is gone before the browser workers start.
import fs from 'node:fs'
import path from 'node:path'
import { build, type Plugin } from 'vite'
import babel from '@rolldown/plugin-babel'
import { linguiTransformerBabelPreset } from '@lingui/vite-plugin'
import { splitCatalogs } from '../../vite/catalog-split.ts'
import { splitIcons } from '../../vite/icon-split.ts'
import { stableInlineStyles } from '../../vite/stable-inline-styles.ts'
import { withLinguiBabelCache } from '../../vite/lingui-babel-cache.ts'

const root = path.resolve(import.meta.dirname, '../..')
const outDir = process.argv[2]

const STORY = 'virtual:maki-story:'
const stories: Plugin = {
  name: 'maki-stories',
  resolveId: (id) => (id === 'virtual:maki-stories' || id.startsWith(STORY) ? `\0${id}` : undefined),
  load(id) {
    if (id === '\0virtual:maki-stories') {
      const files = fs.globSync('src/**/*.stories.tsx', { cwd: root }).map((f) => f.replaceAll('\\', '/'))
      return `export const files = {${files.map((f) => `${JSON.stringify(f)}: () => import(${JSON.stringify(STORY + f)})`).join(',')}}`
    }
    if (id.startsWith(`\0${STORY}`)) {
      const file = path.posix.join(root.replaceAll('\\', '/'), id.slice(STORY.length + 1))
      const order = [...fs.readFileSync(file, 'utf8').matchAll(/^export const (\w+)/gm)].map((m) => m[1])
      return `import * as stories from ${JSON.stringify(file)}; export default stories; export const order = ${JSON.stringify(order)}`
    }
  },
}

// The preview's stylesheets stay in one file and in its import order. Split by route, as the bundler would have them,
// they load ahead of Mantine's and lose to it.
const previewStyles = [...fs.readFileSync(path.join(root, '.storybook/preview.tsx'), 'utf8').matchAll(/^import '(?:\.\.\/)?([^']+\.css)'/gm)].map(
  (m) => m[1].replace(/[.*+?^${}()|[\]\\]/g, '\\$&').replaceAll('/', '[\\\\/]'),
)

const linguiBabel = (await babel({ presets: [linguiTransformerBabelPreset()] })) as unknown as Plugin

await build({
  root,
  configFile: false,
  mode: 'test',
  logLevel: 'warn',
  publicDir: false,
  base: '/',
  define: {
    'process.env.NODE_ENV': JSON.stringify('production'),
    'import.meta.env.VITEST_STORYBOOK': JSON.stringify('false'),
  },
  plugins: [stories, splitCatalogs({ diskCache: true }), splitIcons(), stableInlineStyles(), withLinguiBabelCache(linguiBabel, root)],
  resolve: { alias: { '@locales': path.resolve(root, '../locales') } },
  build: {
    outDir,
    emptyOutDir: true,
    target: 'esnext',
    minify: false,
    cssMinify: false,
    sourcemap: false,
    reportCompressedSize: false,
    modulePreload: false,
    chunkSizeWarningLimit: 1e6,
    rolldownOptions: {
      checks: { ineffectiveDynamicImport: false, pluginTimings: false },
      input: { runner: path.join(root, '.storybook/runner/index.html') },
      output: {
        // Shared code in a few files instead of a thousand small ones: every page would fetch some five hundred.
        // Modules then sit beside others they do not import, so each must still run only when it is first needed.
        strictExecutionOrder: true,
        codeSplitting: {
          groups: [
            { name: 'preview-styles', test: new RegExp(`(?:${previewStyles.join('|')})$`), priority: 50 },
            { name: 'vendor', test: /[\\/]node_modules[\\/].*\.[cm]?js$/, priority: 20 },
            { name: 'app', test: /[\\/](?:src|\.storybook)[\\/](?!.*\.stories\.tsx$).*\.tsx?$/, priority: 10, minShareCount: 2 },
          ],
        },
      },
    },
  },
})
