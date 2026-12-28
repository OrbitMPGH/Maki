import { retryableLazy } from '../../lib/retryableLazy'

export const LazyRewind = retryableLazy(() => import('./Rewind').then((m) => ({ default: m.Rewind })))
