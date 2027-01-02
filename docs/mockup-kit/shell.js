// The app's sidebar, in the markup App.tsx renders (NavLinks, SidebarFooter, UserMenu). Off by
// default; ?shell=1 wraps <main class="mk-page"> in it. ?nav=library picks the active item
// (home, library, add, discover, import, stats, activity, requests, scrobble, health, settings).
// A page can also turn it on with <html data-mk-shell="library">.
;(function () {
  const q = new URLSearchParams(location.search)
  const preset = document.documentElement.dataset.mkShell
  if (q.get('shell') !== '1' && !preset) return
  const active = q.get('nav') || preset || 'library'
  const sections = [
    ['Collection', [['home', 'Home', 'IconHome'], ['library', 'Library', 'IconLibrary'], ['add', 'Add series', 'IconPlus'], ['discover', 'Discover', 'IconCompass'], ['import', 'Import', 'IconFolderDown'], ['stats', 'Stats', 'IconHistory']]],
    ['Automation', [['activity', 'Activity', 'IconActivity'], ['requests', 'Requests', 'IconInbox', 2], ['scrobble', 'Scrobble', 'IconRefreshDot']]],
    ['System', [['health', 'Health', 'IconHeartbeat', 3, 'warn'], ['settings', 'Settings', 'IconSettings']]],
  ]
  const mark =
    '<svg width="30" height="30" viewBox="16 16 64 64" fill="none" aria-hidden="true"><g stroke="#1a1a1a" stroke-width="3.5" stroke-linejoin="round">' +
    '<rect x="22" y="20" width="52" height="56" rx="15" fill="#f4ecd8"/><path d="M22 35 a15 15 0 0 1 15 -15 h22 a15 15 0 0 1 15 15 v2 h-52 z" fill="#20301f"/>' +
    '<path d="M22 61 h52 a15 15 0 0 1 -15 15 h-22 a15 15 0 0 1 -15 -15 z" fill="#20301f"/></g>' +
    '<circle cx="31" cy="52" r="2.8" fill="#f7a8bf"/><circle cx="65" cy="52" r="2.8" fill="#f7a8bf"/>' +
    '<g fill="#1a1a1a"><circle cx="38" cy="46" r="4"/><circle cx="58" cy="46" r="4"/></g>' +
    '<circle cx="39.3" cy="44.6" r="1.3" fill="#fff"/><circle cx="59.3" cy="44.6" r="1.3" fill="#fff"/>' +
    '<path d="M43 53 q5 4 10 0" stroke="#1a1a1a" stroke-width="2.4" stroke-linecap="round" fill="none"/></svg>'
  const links = sections
    .map(
      ([label, items]) =>
        '<div class="mk-stack" style="gap:2px"><p class="nav-section-label" style="margin:0 0 2px">' + label + '</p>' +
        items
          .map(([id, name, icon, count, tone]) =>
            '<a class="nav-link" href="#" data-active="' + (id === active) + '"' + (id === active ? ' aria-current="page"' : '') + '>' +
            '<svg data-icon="' + icon + '" data-size="18" class="nav-icon"></svg>' + name +
            (count ? '<span class="nav-count"' + (tone ? ' data-tone="' + tone + '"' : '') + '>' + count + '</span>' : '') + '</a>')
          .join('') +
        '</div>',
    )
    .join('')
  const nav =
    '<nav class="app-navbar mk-navbar" aria-label="Main">' +
    '<div class="nav-brand-row" style="display:flex;align-items:center;gap:10px;margin:4px 0 14px;padding:0 4px;min-height:44px">' +
    '<span class="brand-mark" role="img" aria-label="Manga manager">' + mark + '</span>' +
    '<span class="brand-wordmark">Maki</span>' +
    '<button class="nav-collapse-toggle mk-icon-button" type="button" aria-label="Collapse sidebar"><svg data-icon="IconLayoutSidebarLeftCollapse" data-size="19"></svg></button></div>' +
    '<button type="button" class="command-palette-trigger"><svg data-icon="IconSearch" data-size="16"></svg><span class="command-palette-trigger-label">Search</span><span class="command-palette-trigger-kbd">Ctrl K</span></button>' +
    '<div class="nav-scroll" style="margin-top:14px;flex:1"><div class="nav-sections mk-stack" style="gap:22px">' + links + '</div></div>' +
    '<div class="nav-footer"><div class="nav-footer-account"><button type="button" class="nav-user">' +
    '<span class="nav-user-avatar mk-avatar">R</span><span class="nav-user-body"><span class="nav-user-name">Reader</span>' +
    '<span class="nav-user-level">Level 12<span class="progress-bar nav-user-xp" data-kind="read" style="height:3px" aria-hidden="true"><span class="progress-bar-fill" style="width:62%"></span></span></span></span></button>' +
    '<button class="mk-icon-button" type="button" aria-label="Notifications"><svg data-icon="IconBell" data-size="19"></svg></button></div>' +
    '<button type="button" class="nav-link nav-footer-help"><svg data-icon="IconHelpCircle" data-size="18" class="nav-icon"></svg>Help &amp; feedback<svg data-icon="IconChevronUp" data-size="12" class="nav-footer-chevron"></svg></button></div>' +
    '</nav>'
  function wrap() {
    const main = document.querySelector('main.mk-page')
    if (!main || main.closest('.mk-shell')) return
    const shell = document.createElement('div')
    shell.className = 'mk-shell'
    main.replaceWith(shell)
    shell.innerHTML = nav + '<div class="mk-shell-main"></div>'
    shell.lastChild.appendChild(main)
    if (typeof makiIcons === 'function') makiIcons(shell.firstChild)
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', wrap)
  else wrap()
})()
