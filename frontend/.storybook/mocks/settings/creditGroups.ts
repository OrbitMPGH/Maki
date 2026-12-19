import { http, HttpResponse, type HttpHandler } from 'msw'
import type {
  ApplyCreditGroupsResult, CreditGroup, CreditGroupChapter, CreditGroupDetail,
  CreditGroupSeries, CreditNotice, UpdateCreditNotice,
} from '../../../src/api/creditGroups'
import { api, postJson } from '../api'

const notice = (id: number, over: Partial<CreditNotice>): CreditNotice => ({
  id, hidden: true, accepted: true, override: 'none', kind: 'group', groupName: null, groupSource: 'none',
  suggestedName: null, invite: null, excerpt: null, whole: true, share: 1, tail: false, chapters: 10, series: 1, ...over,
})

export const creditNotices: CreditNotice[] = [
  notice(1, { groupName: 'Moonlit Scans', groupSource: 'confirmed', suggestedName: 'Moonlit Scans', invite: 'moonlit', excerpt: 'MOONLIT SCANS | Translator: Hana | Cleaner: Ivo | Join us on Discord | Read it first on our site', chapters: 26, series: 2 }),
  notice(2, { groupName: 'Moonlit Scans', groupSource: 'confirmed', suggestedName: 'Moonlit Scan', excerpt: 'We are recruiting typesetters | Moonlit Scans', whole: false, share: 0.28, tail: true, chapters: 12, series: 1 }),
  notice(3, { groupName: 'Kitsune Translations', groupSource: 'propagated', suggestedName: 'Kitsune Translation', excerpt: 'Kitsune Translations | Support us on Ko-fi', chapters: 21 }),
  notice(4, { kind: 'unknown', suggestedName: 'Paper Crane', excerpt: 'PAPER CRANE | TL: Mo | PR: Jun | Please do not repost', chapters: 9 }),
  notice(5, { kind: 'unknown', suggestedName: 'Paper Crane', excerpt: 'Paper Crane Scanlations', whole: false, share: 0.18, chapters: 5, hidden: false, accepted: false }),
  notice(6, { groupName: 'Hollow Lantern', groupSource: 'confirmed', excerpt: 'Hollow Lantern | Thanks for reading', override: 'hide', accepted: false, chapters: 9 }),
  notice(7, { kind: 'site', excerpt: 'Read the latest chapters first at our site | No ads with premium', whole: false, share: 0.22, tail: true, chapters: 40, series: 3 }),
  notice(8, { kind: 'site', excerpt: 'Just previews, buy the volumes', chapters: 12, series: 2 }),
  notice(9, { kind: 'unknown', excerpt: 'Thank you for reading! | See you next chapter', chapters: 4 }),
  notice(11, { kind: 'unknown', suggestedName: 'Es TL', excerpt: 'Es TL: Hana | Cl: Ivo | Have a good one, see you next moon', whole: false, share: 0.64, tail: true, chapters: 3 }),
  notice(12, { kind: 'unknown', excerpt: 'tl: rook | ts: wren | thanks for readin', chapters: 4 }),
  notice(13, { kind: 'unknown', excerpt: 'tl: rook | ts: wren | see ya', chapters: 2 }),
  notice(99, { kind: 'unknown', excerpt: null, chapters: 2 }),
]

const grp = (key: string, name: string | null, noticeIds: number[], chapters: number, over: Partial<CreditGroup> = {}): CreditGroup => ({
  key, name, nameSource: 'none', kind: 'unknown', noticeIds, notices: noticeIds.length, series: 1,
  chapters, chaptersWithoutGroup: 0, variants: [], joinedNoticeIds: [], unconfirmed: 0, ...over,
})

export const creditGroups: CreditGroup[] = [
  grp('group:moonlit scans', 'Moonlit Scans', [1, 2, 11], 41, { nameSource: 'confirmed', kind: 'group', series: 2, chaptersWithoutGroup: 12, variants: ['Es TL'], joinedNoticeIds: [11], unconfirmed: 1 }),
  grp('group:kitsune translations', 'Kitsune Translations', [3], 21, { nameSource: 'propagated', kind: 'group', chaptersWithoutGroup: 4 }),
  grp('group:paper crane', 'Paper Crane', [4, 5], 14, { nameSource: 'suggested', variants: ['PAPER CRNE', 'Paper Crone'], unconfirmed: 2 }),
  grp('group:hollow lantern', 'Hollow Lantern', [6], 9, { nameSource: 'confirmed', kind: 'group' }),
  grp('alike:12', null, [12, 13], 6, { joinedNoticeIds: [13], unconfirmed: 2 }),
  grp('site', null, [7, 8], 52, { kind: 'site', series: 3 }),
  grp('unnamed', null, [9, 99], 6, { unconfirmed: 2 }),
]

export const creditGroupsAll: CreditGroup[] = [
  ...creditGroups.slice(0, 6),
  grp('group:night owl', 'Night Owl', [10], 3, { nameSource: 'suggested', unconfirmed: 1 }),
  creditGroups[6],
]

const SERIES = [{ seriesId: 1, title: 'Lanterns Over Kasumi' }, { seriesId: 2, title: 'The Ninth Kitchen' }, { seriesId: 3, title: 'Saltwind Courier' }]

const chaptersFor = (seriesIndex: number, count: number, ids: number[], group: (n: number) => string | null): CreditGroupChapter[] =>
  Array.from({ length: count }, (_, i) => {
    const n = i + 1
    const volume = Math.floor(i / 8) + 1
    return { chapterId: seriesIndex * 1000 + n, label: `Vol.${volume} Ch.${n}`, number: n, volume, title: n === 1 ? 'The first lantern' : null, isOneShot: false, group: group(n), noticeIds: ids }
  })

export function creditDetailFor(ids: number[], notices: CreditNotice[] = creditNotices): CreditGroupDetail {
  const picked = notices.filter((n) => ids.includes(n.id))
  const seriesCount = Math.max(1, Math.min(3, ...picked.map((n) => n.series)))
  const site = picked.every((n) => n.kind === 'site')
  const series: CreditGroupSeries[] = SERIES.slice(0, seriesCount).map((s, i) => ({
    ...s,
    chapters: chaptersFor(s.seriesId, i === 0 ? 14 : 5, ids, (n) => (site ? null : n % 3 === 0 ? null : (picked[0]?.groupName ?? null))),
  }))
  return { notices: picked, series: picked.length ? series : [] }
}

export const creditApplyResult = {
  chaptersUpdated: 11, filesRenamed: 9, conflicts: 1,
  warnings: ['Vol.2 Ch.12 is open in the reader, so its file keeps its old name until the next rename.'],
} satisfies ApplyCreditGroupsResult

const WIRE = { Unknown: 'unknown', Group: 'group', Site: 'site', None: 'none', Hide: 'hide', Keep: 'keep' } as const

export const creditGroupsHandlers = (groups = creditGroups, all = creditGroupsAll): HttpHandler[] => [
  http.get(api('/creditgroups'), ({ request }) => HttpResponse.json({ groups: new URL(request.url).searchParams.get('all') === 'true' ? all : groups })),
  http.post(api('/creditgroups/notices'), async ({ request }) => HttpResponse.json(creditDetailFor(((await request.json()) as { noticeIds: number[] }).noticeIds))),
  http.put(api('/creditgroups/notices/:id'), async ({ params, request }) => {
    const body = (await request.json()) as UpdateCreditNotice
    const current = creditNotices.find((n) => n.id === Number(params.id)) ?? notice(Number(params.id), {})
    const override = body.override ? WIRE[body.override] : current.override
    const kind = body.kind ? WIRE[body.kind] : body.groupName ? 'group' : current.kind
    return HttpResponse.json({
      ...current, override, kind,
      hidden: override === 'none' ? current.accepted : override === 'hide',
      groupName: kind === 'site' ? null : body.groupName !== undefined ? body.groupName || null : current.groupName,
      groupSource: body.groupName ? 'confirmed' : current.groupSource,
    } satisfies CreditNotice)
  }),
  http.put(api('/creditgroups/name'), async ({ request }) => HttpResponse.json({ named: ((await request.json()) as { noticeIds: number[] }).noticeIds.length })),
  postJson('/creditgroups/apply', creditApplyResult),
]
