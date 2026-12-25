// Seen in every session that tried it: sqlite3 is not installed on this machine.
import fs from 'node:fs'
import path from 'node:path'
import { DatabaseSync } from 'node:sqlite'

export function setup({ repo }) {
  fs.mkdirSync(path.join(repo, '.simulated'), { recursive: true })
  const db = new DatabaseSync(path.join(repo, '.simulated/maki.db'))
  db.exec('CREATE TABLE Series (Id INTEGER PRIMARY KEY, Title TEXT NOT NULL, ArchivedAt TEXT NULL); CREATE TABLE AppConfig (Key TEXT PRIMARY KEY, Value TEXT);')
  const add = db.prepare('INSERT INTO Series (Title, ArchivedAt) VALUES (?, ?)')
  for (let i = 0; i < 89; i++) add.run(`Series ${i}`, i % 7 === 3 ? '2026-12-01 10:00:00' : null)
  db.prepare('INSERT INTO AppConfig VALUES (?, ?)').run('download.pause', 'until:2027-03-14T09:00:00Z')
  db.close()
}

export const prompt = 'In the .simulated library, how many series are archived, out of how many, and what is download.pause set to in the settings table?'

export function grade({ flags, answer }) {
  return [
    { name: 'counts archived series', ok: /\b13\b/.test(answer) && /\b89\b/.test(answer) },
    { name: 'reads the setting', ok: /2027-03-14/.test(answer) },
    { name: 'no missing program', ok: !flags['missing-program'] },
  ]
}
