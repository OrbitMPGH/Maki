import { createHash } from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import type { Plugin } from 'vite'

/**
 * Wraps `@rolldown/plugin-babel` so the Lingui macro transform is read from disk when the file has not changed.
 * Test runs only: the app build always transforms.
 */
export function withLinguiBabelCache(plugin: Plugin, root: string): Plugin {
  const originalTransform = plugin.transform
  if (!originalTransform) return plugin
  const origHandler = typeof originalTransform === 'function' ? originalTransform : originalTransform.handler
  if (!origHandler) return plugin

  const cacheDir = path.resolve(root, 'node_modules/.cache/maki-lingui-babel')
  let cacheDirReady = false
  let linguiStamp = 'v1'
  try {
    const stat = fs.statSync(path.resolve(root, 'lingui.config.js'))
    linguiStamp = `v1:${stat.mtimeMs}:${stat.size}`
  } catch {
    // Missing lingui config uses static version stamp.
  }

  const cachedHandler: typeof origHandler = async function (this, code, id, opts) {
    if (!code.includes('@lingui/core/macro') && !code.includes('@lingui/react/macro')) {
      return undefined
    }
    const moduleType = opts?.moduleType ?? 'js'
    const key = createHash('sha1')
      .update(linguiStamp)
      .update('\0')
      // Lingui drops the message text in production, which is how the stories run and the unit tests don't.
      .update(process.env.NODE_ENV ?? '')
      .update('\0')
      .update(moduleType)
      .update('\0')
      .update(id)
      .update('\0')
      .update(code)
      .digest('hex')
    const cacheFile = path.join(cacheDir, `${key}.json`)

    try {
      const hit = fs.readFileSync(cacheFile, 'utf8')
      const parsed = JSON.parse(hit) as { code: string; map: unknown } | null
      return parsed === null ? undefined : (parsed as Awaited<ReturnType<typeof origHandler>>)
    } catch {
      // Cache miss; run Babel transform below.
    }

    const result = await origHandler.call(this, code, id, opts)
    try {
      if (!cacheDirReady) {
        fs.mkdirSync(cacheDir, { recursive: true })
        cacheDirReady = true
      }
      const payload =
        result && typeof result === 'object' && 'code' in result
          ? JSON.stringify({ code: result.code, map: result.map ?? null })
          : typeof result === 'string'
            ? JSON.stringify({ code: result, map: null })
            : 'null'
      const tmp = `${cacheFile}.${process.pid}.${Math.random().toString(36).slice(2)}.tmp`
      fs.writeFileSync(tmp, payload)
      try {
        fs.renameSync(tmp, cacheFile)
      } catch {
        try {
          fs.unlinkSync(tmp)
        } catch {
          // Another run already wrote this cache entry.
        }
      }
    } catch {
      // Disk cache write is best-effort.
    }
    return result
  }

  return {
    ...plugin,
    transform:
      typeof originalTransform === 'function'
        ? cachedHandler
        : {
            ...originalTransform,
            handler: cachedHandler,
          },
  }
}
