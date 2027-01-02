import { DropFolderSection } from '../DropFolderSection'
import {
  AutoTagRulesSection,
  CreditScanSection,
  LibraryFilesSection,
  MetadataSection,
  NameParsingSection,
  NamingSection,
  NewSeriesDefaultsSection,
  RecommendationIndexSection,
  RecycleBinSection,
  RootFolderRulesSection,
  RootFoldersSection,
  WatermarkSection,
} from '../LibraryCards'
import { PageConversionSection } from '../PageConversionSection'
import { UpscalingSection } from '../UpscalingSection'

export { Layout } from './LibraryTabLayout'

export default function LibraryTabSection({ id }: { id: string }) {
  switch (id) {
    case 'root-folders':
      return <RootFoldersSection />
    case 'root-folder-rules':
      return <RootFolderRulesSection />
    case 'naming':
      return <NamingSection />
    case 'name-parsing':
      return <NameParsingSection />
    case 'drop-folder':
      return <DropFolderSection />
    case 'library-files':
      return <LibraryFilesSection />
    case 'page-conversion':
      return <PageConversionSection />
    case 'upscaling':
      return <UpscalingSection />
    case 'credit-scan':
      return <CreditScanSection />
    case 'watermarks':
      return <WatermarkSection />
    case 'recycle-bin':
      return <RecycleBinSection />
    case 'auto-tag-rules':
      return <AutoTagRulesSection />
    case 'monitoring':
      return <NewSeriesDefaultsSection />
    case 'metadata':
      return <MetadataSection />
    case 'recommendations':
      return <RecommendationIndexSection />
    default:
      return null
  }
}
