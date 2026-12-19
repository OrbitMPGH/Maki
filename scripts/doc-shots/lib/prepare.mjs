import { DatabaseSync } from 'node:sqlite'
import { join } from 'node:path'

const DAY = 86400000
const ALIGNED_KEY = 'docshots.alignedAt'
const RUN_ENDED_KEY = 'docshots.runEndedAt'
const SHIFT_BEFORE = 400 * DAY
const SHIFT_AFTER = 21 * DAY
const SKIP_TABLES = new Set(['AppConfig', 'UserSettings', 'sqlite_stat1', '__EFMigrationsHistory', '__EFMigrationsLock'])
const SKIP_COLUMNS = new Set(['AnimeSignals.StartDate', 'AnimeSignals.EndDate'])
const STAMP = /^(\d{4})-(\d{2})-(\d{2})(?:([ T])(\d{2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?)?(Z|[+-]\d{2}:\d{2})?$/
const FORWARD = /next|expires|until|announced|release|due|scheduled/i

const sqlStamp = (ms, suffix = '') => new Date(ms).toISOString().replace('T', ' ').replace('Z', suffix)

function parse(text) {
  const m = STAMP.exec(text)
  if (!m) return null
  const [, y, mo, d, sep, h, mi, s, frac, tz] = m
  const ms = Date.UTC(+y, +mo - 1, +d, +(h ?? 0), +(mi ?? 0), +(s ?? 0), frac ? Number((frac + '000').slice(0, 3)) : 0)
  return { ms, sep, hasSeconds: s !== undefined, frac, tz: tz ?? '' }
}

function format(p, ms) {
  const d = new Date(ms)
  const pad = (n, w = 2) => String(n).padStart(w, '0')
  const date = `${d.getUTCFullYear()}-${pad(d.getUTCMonth() + 1)}-${pad(d.getUTCDate())}`
  if (!p.sep) return date
  let time = `${pad(d.getUTCHours())}:${pad(d.getUTCMinutes())}`
  if (p.hasSeconds) time += `:${pad(d.getUTCSeconds())}`
  if (p.frac) time += '.' + (pad(d.getUTCMilliseconds(), 3) + p.frac.slice(3)).slice(0, p.frac.length).padEnd(p.frac.length, '0')
  return `${date}${p.sep}${time}${p.tz}`
}

function shiftDates(db, aligned, runEnded, now) {
  const [lo, hi, sinceAligned, sinceRun] = [aligned - SHIFT_BEFORE, aligned + SHIFT_AFTER, now - aligned, Math.max(0, now - Math.max(runEnded, aligned))]
  let changed = 0
  for (const { name: table } of db.prepare("select name from sqlite_master where type = 'table'").all()) {
    if (SKIP_TABLES.has(table)) continue
    for (const col of db.prepare(`pragma table_info("${table}")`).all()) {
      if (!/TEXT/i.test(col.type) || SKIP_COLUMNS.has(`${table}.${col.name}`)) continue
      const rows = db.prepare(`select rowid id, "${col.name}" v from "${table}" where "${col.name}" glob '[12][0-9][0-9][0-9]-[01][0-9]-[0-3][0-9]*'`).all()
      if (!rows.length) continue
      const update = db.prepare(`update "${table}" set "${col.name}" = ? where rowid = ?`)
      const forward = FORWARD.test(col.name)
      for (const { id, v } of rows) {
        const p = parse(v)
        if (!p || p.ms < lo || p.ms > hi) continue
        const delta = p.ms <= aligned ? sinceAligned : sinceRun
        let next = p.ms + (p.sep ? delta : Math.round(delta / DAY) * DAY)
        if (!forward && next > now) next = now - 60000
        if (next === p.ms) continue
        update.run(format(p, next), id)
        changed++
      }
    }
  }
  return changed
}

const getConfig = (db, key) => db.prepare('select Value from AppConfig where Key = ?').get(key)?.Value
const setConfig = (db, key, value) =>
  db.prepare('insert into AppConfig (Key, Value) values (?, ?) on conflict(Key) do update set Value = excluded.Value').run(key, value)

function stageStates(db, states) {
  const seriesId = (title) => {
    const row = db.prepare('select Id from Series where Title like ? order by Id limit 1').get(`%${title}%`)
    if (!row) throw new Error(`No series titled like "${title}" in the showcase library.`)
    return row.Id
  }
  const forChapters = (list, fn) => {
    for (const { series, numbers } of list ?? []) {
      const id = seriesId(series)
      for (const n of numbers) {
        const c = db.prepare('select Id, ChapterFileId from Chapters where SeriesId = ? and Number = ?').get(id, n)
        if (c) fn(c)
      }
    }
  }

  // Keep only the files intentionally staged as missing; clear all other missing-file records.
  const keepMissing = new Set()
  forChapters(states.missing, (c) => { if (c.ChapterFileId) keepMissing.add(c.ChapterFileId) })
  const stale = db.prepare('select Id, ChapterFileId from HealthFiles where Size < 0').all().filter((r) => !keepMissing.has(r.ChapterFileId))
  for (const sql of ['delete from HealthFindings where FileId = ?', 'delete from HealthFileVersions where FileId = ?', 'delete from HealthFiles where Id = ?']) {
    const stmt = db.prepare(sql)
    for (const r of stale) stmt.run(r.Id)
  }

  const stamp = sqlStamp(Date.now())
  const missingJson = JSON.stringify({
    status: 'complete', hash: null, pages: [],
    problems: [{ kind: 'missing', severity: 'error', messageKey: 'health.finding.missing', paramsJson: null }], verified: true,
  })
  forChapters(states.missing, (c) => {
    if (!c.ChapterFileId || db.prepare('select 1 from HealthFiles where ChapterFileId = ?').get(c.ChapterFileId)) return
    const f = db.prepare('select RelativePath, SeriesId from ChapterFiles where Id = ?').get(c.ChapterFileId)
    const root = db.prepare('select RootFolderId from Series where Id = ?').get(f.SeriesId).RootFolderId
    db.prepare(
      `insert into HealthFiles (RootFolderId, SeriesId, ChapterFileId, RelativePath, Version, Size, ModifiedAt, AnalyzerVersion, Status, AnalysisJson, AnalyzedAt, Removed, VerifiedVersion)
       values (?, ?, ?, ?, ?, -1, '0001-01-01 00:00:00', 5, 'complete', ?, ?, 0, 2)`,
    ).run(root, f.SeriesId, c.ChapterFileId, f.RelativePath.replaceAll('/', '\\'), crypto.randomUUID().replaceAll('-', ''), missingJson, stamp)
  })
  for (const hf of db.prepare('select Id, Version from HealthFiles where Size < 0').all()) {
    if (db.prepare('select 1 from HealthFindings where FileId = ? and Version = ?').get(hf.Id, hf.Version)) continue
    db.prepare(
      `insert into HealthFindings (FileId, Version, Kind, Severity, Message, State, CreatedAt, MessageKey, ParamsJson)
       values (?, ?, 'missing', 'error', '', 'open', ?, 'health.finding.missing', null)`,
    ).run(hf.Id, hf.Version, stamp)
  }

  const removedAt = sqlStamp(Date.now() - 2 * DAY, '0000')
  forChapters(states.removed, (c) => {
    if (c.ChapterFileId) {
      db.prepare('delete from HealthFiles where ChapterFileId = ?').run(c.ChapterFileId)
      db.prepare('update Chapters set ChapterFileId = null where Id = ?').run(c.Id)
      db.prepare('delete from ChapterFiles where Id = ? and not exists (select 1 from Chapters where ChapterFileId = ?)').run(c.ChapterFileId, c.ChapterFileId)
    }
    db.prepare('update Chapters set FileRemovedAt = coalesce(FileRemovedAt, ?), FileAutoRemoved = 1, Wanted = 0 where Id = ?').run(removedAt, c.Id)
  })
  forChapters(states.delisted, (c) => db.prepare('update Chapters set DelistedAt = coalesce(DelistedAt, ?) where Id = ?').run(removedAt, c.Id))
  forChapters(states.wanted, (c) => { if (!c.ChapterFileId) db.prepare('update Chapters set Wanted = 1 where Id = ?').run(c.Id) })

  const archivedAt = sqlStamp(Date.now() - 5 * DAY, '0000')
  for (const title of states.archived ?? []) {
    db.prepare('update Series set ArchivedAt = coalesce(ArchivedAt, ?), ArchivedByUserId = coalesce(ArchivedByUserId, 1) where Id = ?').run(archivedAt, seriesId(title))
  }
  return [`cleared ${stale.length} missing-file records`]
}

function quietTrackers(db, now) {
  setConfig(db, 'scrobble.lastsyncat', new Date(now).toISOString())
  setConfig(db, 'mangabaka.dumprefreshedat', new Date(now - DAY).toISOString())
  const fixed = db.prepare(
    `update SeriesScrobbleStates set Error = null, Status = 'reading',
       Chapter = (select count(*) from ChapterProgress p where p.SeriesId = SeriesScrobbleStates.SeriesId and p.UserId = SeriesScrobbleStates.UserId and p.Completed = 1)
     where Error is not null`,
  ).run().changes
  const dropped = db.prepare("delete from ScrobbleLog where Level = 'error'").run().changes
  const inbox = db.prepare('delete from UserNotifications where MessageKey is not null').run().changes
  return `quietened trackers (${fixed} states, ${dropped} log errors) and the inbox (${inbox} added by runs)`
}

export function prepare(configDir, states, now = Date.now()) {
  const db = new DatabaseSync(join(configDir, 'maki.db'))
  try {
    db.exec('pragma busy_timeout = 5000; begin immediate')
    let aligned = Date.parse(getConfig(db, ALIGNED_KEY) ?? '')
    if (Number.isNaN(aligned)) aligned = parse(db.prepare('select max(EndedAt) m from ReadingSessions').get().m).ms + 3 * 3600000
    const runEnded = Date.parse(getConfig(db, RUN_ENDED_KEY) ?? '') || aligned
    const shifted = shiftDates(db, aligned, runEnded, now)
    setConfig(db, ALIGNED_KEY, new Date(now).toISOString())
    db.prepare('delete from AppConfig where Key = ?').run(RUN_ENDED_KEY)
    const log = [...stageStates(db, states), quietTrackers(db, now)]
    db.exec('commit; pragma wal_checkpoint(truncate)')
    return { days: (now - aligned) / DAY, shifted, log }
  } catch (err) {
    if (db.isTransaction) db.exec('rollback')
    throw err
  } finally {
    db.close()
  }
}

export function markRunEnded(configDir, at = Date.now()) {
  const db = new DatabaseSync(join(configDir, 'maki.db'))
  try {
    db.exec('pragma busy_timeout = 5000')
    setConfig(db, RUN_ENDED_KEY, new Date(at).toISOString())
  } finally {
    db.close()
  }
}
