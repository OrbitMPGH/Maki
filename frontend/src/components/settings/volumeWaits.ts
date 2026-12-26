export type VolumeWait = 'indexer' | 'client' | 'scan'

/**
 * What the Volume releases card still waits for, by the server's rule (`UpgradeVolumeSearchJob`): a
 * torrent needs an indexer and a download client, and only the search for volumes needs the daily
 * scan. A fact that has not loaded yet makes the answer undefined, so nothing is called missing too early.
 */
export function volumeWaits(facts: {
  indexer: boolean | undefined
  client: boolean | undefined
  scan: boolean | undefined
  volumeSearch: boolean | undefined
}): VolumeWait[] | undefined {
  const { indexer, client, scan, volumeSearch } = facts
  if (indexer === undefined || client === undefined || scan === undefined || volumeSearch === undefined) return undefined
  const waits: VolumeWait[] = []
  if (!indexer) waits.push('indexer')
  if (!client) waits.push('client')
  if (volumeSearch && !scan) waits.push('scan')
  return waits
}
