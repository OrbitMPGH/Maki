import fs from 'node:fs'

/** Every story file, with the same extensions as `stories` in `.storybook/main.ts`. */
export const storyFiles = (root: string) =>
  fs.globSync('src/**/*.stories.{js,jsx,mjs,ts,tsx}', { cwd: root }).map((f) => f.replaceAll('\\', '/'))
