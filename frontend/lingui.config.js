import { defineConfig } from '@lingui/cli'
import { formatter } from '@lingui/format-po'

export default defineConfig({
  sourceLocale: 'en', fallbackLocales: { default: 'en' }, locales: [ 'en', 'de', 'fr', 'es', 'pt-BR', 'pl', 'ru', 'tr', 'ja', 'zh-Hans', 'ko'],
  catalogs: [{ path: '<rootDir>/../locales/{locale}/client', include: ['<rootDir>/src'] }], format: formatter({ lineNumbers: false }),
})
