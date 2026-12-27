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
import { SettingsGroup, SettingsPlace } from '../SettingsGroup'
import { UpscalingSection } from '../UpscalingSection'

/** The Library tab in sections. */
export function Layout() {
  return (
    <>
      <SettingsGroup section="folders">
        <SettingsPlace entry="root-folders" as="rows">
          <RootFoldersSection />
        </SettingsPlace>
        <SettingsPlace entry="root-folder-rules" as="page">
          <RootFolderRulesSection />
        </SettingsPlace>
        <SettingsPlace entry="drop-folder" as="page">
          <DropFolderSection />
        </SettingsPlace>
        <SettingsPlace entry="name-parsing" as="page">
          <NameParsingSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="files">
        <SettingsPlace entry="naming" as="page">
          <NamingSection />
        </SettingsPlace>
        <SettingsPlace entry="library-files" as="rows">
          <LibraryFilesSection />
        </SettingsPlace>
        <SettingsPlace entry="page-conversion" as="page">
          <PageConversionSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="pages">
        <SettingsPlace entry="credit-scan" as="page">
          <CreditScanSection />
        </SettingsPlace>
        <SettingsPlace entry="watermarks" as="page">
          <WatermarkSection />
        </SettingsPlace>
        <SettingsPlace entry="upscaling" as="page">
          <UpscalingSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="new-series">
        <SettingsPlace entry="monitoring" as="rows">
          <NewSeriesDefaultsSection />
        </SettingsPlace>
        <SettingsPlace entry="auto-tag-rules" as="page">
          <AutoTagRulesSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="catalogue">
        <SettingsPlace entry="metadata" as="page">
          <MetadataSection />
        </SettingsPlace>
        <SettingsPlace entry="recommendations" as="page">
          <RecommendationIndexSection />
        </SettingsPlace>
      </SettingsGroup>
      <SettingsGroup section="trash">
        <SettingsPlace entry="recycle-bin" as="page">
          <RecycleBinSection />
        </SettingsPlace>
      </SettingsGroup>
    </>
  )
}
