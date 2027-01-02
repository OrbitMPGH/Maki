/** Matches offline-reachable route and lazy overlay modules that `sw.js` precaches on install. */
export const OFFLINE_ROUTE =
  /[\\/]src[\\/](?:pages[\\/](?:(?:HomePage|LibraryPage)|series[\\/](?:SeriesDetailPage|SeriesInlineWindows)|reader[\\/](?:ReaderPage|ReaderSettings|ReaderChapterEnd))|components[\\/](?:SeriesFilesSection|notes[\\/](?:NotesPanel|NotesDropdown)|library[\\/](?:LibraryTable|LibraryFilterPanel)|series[\\/](?:SeriesActionsMenu|RatingPanel|LastPagesEnlarged)))\.tsx$/
