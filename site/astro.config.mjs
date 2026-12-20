import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
const sec = (label, items) => ({ label, collapsed: true, items });
const sub = (prefix, slugs) => slugs.map((s) => `${prefix}/${s}`);
export default defineConfig({
  site: 'https://orbitmpgh.github.io', base: '/Maki',
  integrations: [starlight({
    title: 'Maki', description: 'Documentation for Maki, the self-hosted manga manager with a reader built in.',
    logo: { src: './public/favicon.svg' }, favicon: '/favicon.svg', lastUpdated: true,
    social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/OrbitMPGH/Maki' }],
    editLink: { baseUrl: 'https://github.com/OrbitMPGH/Maki/edit/main/site/' },
    customCss: ['@fontsource/onest/400.css', '@fontsource/onest/500.css', '@fontsource/onest/600.css', '@fontsource/onest/700.css', '@fontsource/jetbrains-mono/400.css', './src/styles/maki.css'],
    sidebar: [
      sec('Introduction', sub('introduction', ['what-is-maki', 'how-it-works', 'legal'])),
      sec('Features', ['features', ...sub('features', ['reader', 'reading-apps', 'trackers', 'monitoring-and-downloads', 'files-and-library', 'discover', 'page-enhance', 'stats', 'administration'])]),
      sec('Installation', [
        sec('Docker', sub('installation', ['docker-compose', 'companions', 'volumes-and-permissions'])), sec('Unraid', sub('installation', ['unraid', 'unraid-paths'])), sec('Windows', ['installation/windows']),
        sec('Linux', ['installation/linux']), sec('From source', ['installation/from-source']),
        sec('After installing', sub('installation', ['first-run', 'upgrading', 'reverse-proxy-https', 'access-log-crowdsec', 'single-sign-on'])),
      ]),
      sec('Guides', [
        sec('Getting started', sub('guides/getting-started', ['add-your-first-series', 'activity-and-queue', 'import-existing-library', 'import-mihon-backup'])),
        sec('Reading in other apps', sub('guides/reading', ['maki-reader', 'chapter-notes', 'offline-and-app', 'opds-apps', 'koreader', 'kavita', 'komga-apps', 'progress-sync'])),
        sec('Sources and downloads', sub('guides/sources', ['built-in-sources', 'choosing-sources', 'flaresolverr', 'suwayomi', 'torrents', 'custom-sources', 'mirror-overrides'])),
        sec('Library and files', sub('guides/library', ['folder-layout', 'cbz-and-comicinfo', 'chapter-upgrades', 'page-conversion', 'page-enhance', 'archiving', 'retention'])),
        sec('Trackers', sub('guides/trackers', ['connect', 'what-counts-as-read', 'ratings'])),
        sec('Recommendations', sub('guides/recommendations', ['how-it-works', 'rails', 'local-database', 'feedback', 'follow-creators', 'custom-rails'])),
        sec('Running Maki', sub('guides/running', ['users-and-access', 'two-factor-and-api-keys', 'notifications', 'backup-restore', 'stats-and-rewind', 'health-checks'])),
      ]),
      sec('Reference', sub('reference', ['settings', 'environment-variables', 'api', 'ports-and-paths'])),
      sec('Contribution', sub('contribution', ['ways-to-help', 'translating', 'development', 'architecture', 'add-a-source', 'tests-and-ci', 'pull-requests', 'writing-docs'])),
      sec('Q&A', sub('qa', ['faq', 'install', 'sources', 'reading', 'recommendations', 'accounts', 'troubleshooting'])),
    ],
  })],
});
