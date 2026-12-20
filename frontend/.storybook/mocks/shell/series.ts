import type { SeriesDto } from '@/api/types'
import { baseSeriesDto, catalogue } from '../shared'

export const paletteSeries: SeriesDto[] = catalogue.map((e) => baseSeriesDto(e))
