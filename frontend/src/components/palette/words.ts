import type { I18n, MessageDescriptor } from '@lingui/core'
import { msg } from '@lingui/core/macro'
import type { Vocabulary } from './asked'

/** A comma-separated list, in the language of the app and in English. English is written twice, since a built app doesn't keep the source texts. */
export type Words = readonly [MessageDescriptor, string]

const COMMENT = 'Words typed into the search window, separated by commas. Use the words people would type in your language.'

export const ACTION_WORDS = {
  pause: [
    msg({ message: 'pause, pause downloads, hold downloads, stop downloads', comment: COMMENT }),
    'pause, pause downloads, hold downloads, stop downloads',
  ],
  resume: [
    msg({ message: 'resume, resume downloads, start downloads, unpause', comment: COMMENT }),
    'resume, resume downloads, start downloads, unpause',
  ],
  background: [
    msg({ message: 'background, theme, dark, light, dark mode, light mode, night mode', comment: COMMENT }),
    'background, theme, dark, light, dark mode, light mode, night mode',
  ],
  backup: [
    msg({ message: 'backup, back up, back up now, save a backup', comment: COMMENT }),
    'backup, back up, back up now, save a backup',
  ],
  pick: [
    msg({ message: 'pick something, lucky, random, dice, surprise me, what to read', comment: COMMENT }),
    'pick something, lucky, random, dice, surprise me, what to read',
  ],
  add: [msg({ message: 'add, new series', comment: COMMENT }), 'add, new series'],
} satisfies Record<string, Words>

const ASKED: Record<keyof Vocabulary, Words> = {
  read: [msg({ message: 'read, open', comment: `${COMMENT} Before a series and a chapter: "read kubo 54".` }), 'read, open'],
  mark: [
    msg({
      message: 'mark read, mark as read, mark read to, mark read up to, mark, read, read to, read up to, read until',
      comment: `${COMMENT} Between a series and a chapter: "kubo read to 54".`,
    }),
    'mark read, mark as read, mark read to, mark read up to, mark, read, read to, read up to, read until',
  ],
  rate: [msg({ message: 'rate, score', comment: `${COMMENT} Before a series: "rate kubo".` }), 'rate, score'],
  check: [
    msg({ message: 'check, refresh, check for chapters', comment: `${COMMENT} Before a series: "check kubo".` }),
    'check, refresh, check for chapters',
  ],
  chapter: [
    msg({ message: 'chapter, ch, chap', comment: `${COMMENT} Before a number: "chapter 54".` }),
    'chapter, ch, chap',
  ],
  volume: [msg({ message: 'volume, vol, v', comment: `${COMMENT} Before a number: "volume 3".` }), 'volume, vol, v'],
}

export const listed = ([local, english]: Words, i18n: I18n): string[] => [
  ...new Set(
    `${i18n._(local)},${english}`
      .split(',')
      .map((word) => word.trim().toLocaleLowerCase())
      .filter(Boolean),
  ),
]

export const vocabulary = (i18n: I18n): Vocabulary => ({
  read: listed(ASKED.read, i18n),
  mark: listed(ASKED.mark, i18n),
  rate: listed(ASKED.rate, i18n),
  check: listed(ASKED.check, i18n),
  chapter: listed(ASKED.chapter, i18n),
  volume: listed(ASKED.volume, i18n),
})
