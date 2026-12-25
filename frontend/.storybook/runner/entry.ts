// The page side of `npm run test-storybook`: loads one story file at a time from the bundle and runs its stories
// the way @storybook/addon-vitest does (composeStory + run under the same project annotations).
import { composeConfigs, composeStory, getCsfFactoryAnnotations, setProjectAnnotations } from 'storybook/preview-api'
import { isExportStory } from 'storybook/internal/csf'
import { MINIMAL_VIEWPORTS } from 'storybook/viewport'
import * as reactPreview from '@storybook/react/entry-preview'
import * as reactArgTypes from '@storybook/react/entry-preview-argtypes'
import * as mswPreview from 'msw-storybook-addon/preview'
import { configure } from 'storybook/test'
import * as preview from '../preview'

export interface StoryResult {
  name: string
  ms: number
  /** Set when the story failed: every attempt's error, last one last. */
  error?: string
}

/** Sent as each story starts, with the result of the one before it, so a page that wedges loses nothing it finished. */
export interface Progress {
  file: string
  name: string
  previous?: StoryResult
}

export interface RunOutcome {
  last?: StoryResult
  /** `last` timed out and may still be running, which would hold up every story after it on this page. */
  stuck: boolean
  skipped: number
  unhandled: string[]
}

interface RunOptions {
  timeout: number
  retries: number
  /** Run only stories whose "file > name" matches. */
  grep?: string
  /** Stories an earlier page already finished. */
  skip: string[]
}

declare global {
  interface Window {
    __makiRun: (file: string, options: RunOptions) => Promise<RunOutcome>
    __makiViewport: (width: number, height: number) => Promise<void>
    __makiProgress: (event: Progress) => Promise<void>
  }
}

// Each entry is a story file's own namespace object: the chunk a dynamic import returns can carry extra exports.
import { files } from 'virtual:maki-stories'

setProjectAnnotations(composeConfigs([reactPreview, reactArgTypes, mswPreview, preview]))

// Every failed poll inside waitFor prints the whole DOM into an error that is thrown away. waitFor prints it itself
// when it gives up, so only the polls go without.
let fullError: (message: string | null, container: Element) => Error
configure((config) => {
  fullError = config.getElementError
  return {}
})
configure({
  getElementError(message, container) {
    let polling = false
    configure((config) => {
      polling = (config as unknown as { _disableExpensiveErrorDiagnostics: boolean })._disableExpensiveErrorDiagnostics
      return {}
    })
    if (!polling) return fullError(message, container)
    const error = new Error(message ?? '')
    error.name = 'TestingLibraryElementError'
    return error
  },
})

let annotationsReady: Promise<unknown> | undefined
const annotations = () =>
  (globalThis as unknown as { globalProjectAnnotations: { beforeAll?: () => Promise<unknown> } }).globalProjectAnnotations

const describe = (error: unknown): string =>
  error instanceof Error ? (error.stack?.includes(error.message) ? error.stack : `${error.name}: ${error.message}\n${error.stack ?? ''}`) : String(error)

// An error nothing caught fails the run, as it does under Vitest. ResizeObserver's "loop completed" notice carries
// no `error` object and is not one.
const unhandled: string[] = []
let current = ''
window.addEventListener('error', (event) => {
  if (event.error != null) unhandled.push(`${current}\n${describe(event.error)}`)
})
window.addEventListener('unhandledrejection', (event) => {
  unhandled.push(`${current}\n${describe(event.reason)}`)
})

// The addon's defaults: 1200x900 unless the story picks a named viewport through its globals or parameters.
async function applyViewport(story: { parameters: Record<string, any>; globals: Record<string, any> }) {
  const param = story.parameters.viewport ?? {}
  const disabled = param.disable || param.disabled
  const wanted = disabled ? undefined : (story.globals.viewport?.value ?? param.defaultViewport)
  const known: Record<string, { styles?: { width: string; height: string } | null }> = {
    ...MINIMAL_VIEWPORTS,
    ...param.viewports,
    ...param.options,
  }
  const styles = wanted ? known[wanted]?.styles : undefined
  const width = styles ? parseInt(styles.width, 10) : 1200
  const height = styles ? parseInt(styles.height, 10) : 900
  if (window.innerWidth !== width || window.innerHeight !== height) await window.__makiViewport(width, height)
}

const sentenceCase = (name: string) => name.replace(/([a-z0-9])([A-Z])/g, '$1 $2').replace(/([A-Z])([A-Z][a-z])/g, '$1 $2')

window.__makiRun = async (file, { timeout, retries, grep, skip }) => {
  await (annotationsReady ??= Promise.resolve(annotations().beforeAll?.()))
  const { default: module, order } = await files[file]()
  const meta = module.default as Record<string, any>
  meta.title ??= file.replace(/^src\//, '').replace(/\.stories\.tsx$/, '')
  const pattern = grep ? new RegExp(grep, 'i') : null
  const results: StoryResult[] = []
  let skipped = 0
  let stuck = false
  unhandled.length = 0
  // A namespace lists its exports alphabetically; stories run in the order they are written.
  const names = Object.keys(module).sort((a, b) => order.indexOf(a) - order.indexOf(b))
  for (const exportName of names) {
    const story = module[exportName]
    if (exportName === 'default' || !isExportStory(exportName, meta as never)) continue
    const parts = getCsfFactoryAnnotations(story as never, meta as never)
    const name = sentenceCase(exportName)
    if (skip.includes(name)) continue
    if (pattern && !pattern.test(`${file} > ${name}`)) {
      skipped++
      continue
    }
    current = `${file} > ${name}`
    await window.__makiProgress({ file, name, previous: results.at(-1) })
    const started = performance.now()
    let error: string | undefined
    for (let attempt = 0; attempt <= retries && !stuck; attempt++) {
      error = undefined
      let timer: ReturnType<typeof setTimeout> | undefined
      try {
        // Composed per attempt, so a retry starts from fresh args and reports.
        const composed = composeStory(parts.story as never, parts.meta as never, undefined, annotations() as never, exportName)
        await Promise.race([
          applyViewport(composed as never).then(() => composed.run()),
          new Promise((_, reject) => {
            timer = setTimeout(() => {
              stuck = true
              reject(new Error(`Story timed out in ${timeout}ms`))
            }, timeout)
          }),
        ])
      } catch (e) {
        error = describe(e)
      } finally {
        clearTimeout(timer)
      }
      if (error === undefined) break
    }
    results.push({ name, ms: Math.round(performance.now() - started), ...(error === undefined ? {} : { error }) })
    if (stuck) break
  }
  return { last: results.at(-1), stuck, skipped, unhandled: unhandled.splice(0) }
}
