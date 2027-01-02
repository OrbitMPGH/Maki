// Sets the theme attributes before first paint. theme-context.tsx owns them after mount.
;(function () {
  var grounds = { tinted: '#0b0b0b', night: '#0b0d13', charcoal: '#0f0f0f', moss: '#0e100e', cover: '#0b0b0b', oled: '#000000' }
  // Background ids that name a different ground in theme.css.
  var groundOf = { oled: 'ink', paper: 'paper' }
  var accents = ['indigo', 'rose', 'blush', 'emerald', 'amber', 'vermilion', 'teal', 'plum']
  // Same table as LEGACY_PRESETS in theme-context.tsx.
  var legacyPresets = {
    indigo: ['night', 'indigo'],
    rose: ['night', 'rose'],
    blush: ['night', 'blush'],
    emerald: ['night', 'emerald'],
    amber: ['night', 'amber'],
    light: ['light', 'indigo'],
    system: ['system', 'indigo']
  }
  var background = 'tinted'
  var accent = 'blush'
  try {
    var legacy = localStorage.getItem('maki-theme')
    var mapped = legacy !== null && Object.prototype.hasOwnProperty.call(legacyPresets, legacy) ? legacyPresets[legacy] : null
    if (mapped) {
      background = mapped[0]
      accent = mapped[1]
    }
    background = localStorage.getItem('maki-background') || background
    accent = localStorage.getItem('maki-accent') || accent
    // "Faster animations" (lib/motionPrefs.ts), which shortens every --dur-* token in theme.css.
    if (localStorage.getItem('maki-fast-motion') === 'on') document.documentElement.dataset.motion = 'fast'
  } catch {}
  // The Accessibility settings (lib/a11yPrefs.ts applyA11yAttributes, which this mirrors): one
  // stored record of the choices that differ from the defaults, "Match system" resolved here.
  var a11y = {}
  try {
    a11y = JSON.parse(localStorage.getItem('maki-a11y') || '{}') || {}
  } catch {}
  var rootData = document.documentElement.dataset
  function query(q) {
    return matchMedia(q).matches
  }
  if (a11y.reduceMotion === 'always' || query('(prefers-reduced-motion: reduce)')) rootData.reduceMotion = ''
  if (a11y.contrast === 'on' || (a11y.contrast !== 'off' && query('(prefers-contrast: more)'))) rootData.contrast = 'more'
  if (a11y.transparency === 'reduce' || query('(prefers-reduced-transparency: reduce)')) rootData.transparency = 'reduce'
  if (a11y.palette === 'redgreen' || a11y.palette === 'blueyellow') rootData.cvd = a11y.palette
  if (a11y.largeTargets === true) rootData.targets = 'large'
  if (a11y.underlineLinks === true) rootData.links = 'underline'
  if ([125, 150, 175, 200].indexOf(a11y.textScale) >= 0) rootData.textScale = String(a11y.textScale)
  if (a11y.readableFont === true) rootData.font = 'readable'
  if (a11y.wideSpacing === true) rootData.textSpacing = 'wide'
  var light =
    background === 'light' || background === 'paper' || (background === 'system' && !matchMedia('(prefers-color-scheme: dark)').matches)
  var known = Object.prototype.hasOwnProperty.call(grounds, background)
  var ground = groundOf[background] || (known ? background : 'tinted')
  var root = document.documentElement
  root.dataset.ground = ground
  root.dataset.accent = accents.indexOf(accent) < 0 ? 'blush' : accent
  root.dataset.theme = light ? 'light' : 'dark'
  // Mantine sets this on mount; set now, native scrollbars and controls paint light on a dark ground
  // until then.
  root.setAttribute('data-mantine-color-scheme', light ? 'light' : 'dark')
  // Each accent's --brand in theme.css, which the tinted, cover and paper grounds mix into --app-bg.
  var brands = { indigo: '#6d7dff', blush: '#ee7fa4', rose: '#f52069', emerald: '#1bc97a', amber: '#f0ad14', vermilion: '#ef5634', teal: '#17ab9d', plum: '#b84cbc' }
  var lightBrands = { blush: '#c4476e', teal: '#0b766d' }
  var brand = (light && lightBrands[root.dataset.accent]) || brands[root.dataset.accent]
  // color-mix(in srgb, base share%, brand), so the status bar matches the page from the first frame.
  function mix(base, share) {
    var out = '#'
    for (var i = 1; i < 7; i += 2) {
      var v = Math.round(parseInt(base.substr(i, 2), 16) * share + parseInt(brand.substr(i, 2), 16) * (1 - share))
      out += (v < 16 ? '0' : '') + v.toString(16)
    }
    return out
  }
  var bar = grounds[known ? background : 'tinted']
  if (background === 'paper') bar = mix('#efe9dd', 0.96)
  else if (light) bar = '#f3f4fa'
  else if (ground === 'tinted') bar = mix('#0b0b0b', 0.96)
  else if (ground === 'cover') bar = mix('#0b0b0b', 0.93)
  var meta = document.querySelector('meta[name="theme-color"]')
  if (meta) meta.setAttribute('content', bar)
})()

// Starts the resolved language's catalogue downloading beside the main chunk instead of after it.
// The build lists each catalogue's file in a meta tag; the pick mirrors resolveInitialLocale in
// i18n.ts (stored choice, then the browser's list, then English).
;(function () {
  try {
    var meta = document.querySelector('meta[name="maki-catalogs"]')
    if (!meta) return
    var files = JSON.parse(meta.getAttribute('content') || '{}')
    var codes = Object.keys(files)
    var match = function (tag) {
      var wanted = typeof tag === 'string' ? tag.trim().toLowerCase() : ''
      if (!wanted) return null
      var primary = wanted.split('-')[0]
      var i
      for (i = 0; i < codes.length; i++) if (codes[i].toLowerCase() === wanted) return codes[i]
      for (i = 0; i < codes.length; i++) if (codes[i].split('-')[0].toLowerCase() === primary) return codes[i]
      return null
    }
    var code = null
    try {
      code = match(localStorage.getItem('maki-language'))
    } catch {}
    var tags = navigator.languages || [navigator.language]
    for (var i = 0; !code && i < tags.length; i++) code = match(tags[i])
    var href = files[code || 'en']
    if (href) {
      var link = document.createElement('link')
      link.rel = 'modulepreload'
      link.href = href
      document.head.appendChild(link)
    }

    var path = window.location.pathname || '/'
    var effectivePath = path
    var signedOut = false
    try {
      signedOut = localStorage.getItem('maki-signed-in') === '0'
      if (path === '/' && !signedOut) {
        var savedStart = localStorage.getItem('maki-start-route')
        if (savedStart === '/home' || savedStart === '/library' || savedStart === '/discover') {
          effectivePath = savedStart
        }
      }
    } catch {}
    var seriesMatch = /^\/series\/(\d+)\/?$/.exec(effectivePath)
    var readerMatch = /^\/read\/(\d+)\/?$/.exec(effectivePath)
    var routeMeta = document.querySelector('meta[name="maki-routes"]')
    if (routeMeta && !signedOut) {
      var routes = JSON.parse(routeMeta.getAttribute('content') || '{}')
      var routeHrefs =
        effectivePath === '/' || effectivePath === '/home' || effectivePath === '/home/'
          ? routes.home
          : effectivePath === '/library' ||
              effectivePath === '/library/' ||
              effectivePath === '/library/archived' ||
              effectivePath === '/library/archived/'
            ? routes.library
            : effectivePath === '/discover' || effectivePath.indexOf('/discover/') === 0
              ? routes.discover
              : seriesMatch
                ? routes.series
                : readerMatch
                  ? routes.reader
                  : null
      if (typeof routeHrefs === 'string') routeHrefs = [routeHrefs]
      if (Array.isArray(routeHrefs)) {
        for (var r = 0; r < routeHrefs.length; r++) {
          var rlink = document.createElement('link')
          if (/\.css(?:$|\?)/.test(routeHrefs[r])) {
            rlink.rel = 'preload'
            rlink.as = 'style'
          } else {
            rlink.rel = 'modulepreload'
          }
          rlink.href = routeHrefs[r]
          document.head.appendChild(rlink)
        }
      }
    }

    // Start bootstrap and initial route bundle fetches beside the JS/CSS download so server data
    // arrives before React finishes mounting instead of waiting in a serial post-hydration waterfall.
    if (navigator.onLine !== false && typeof fetch === 'function') {
      var lang = code || 'en'
      var isAuthRoute = path === '/login' || path.indexOf('/login/') === 0 || path === '/setup' || path.indexOf('/setup/') === 0
      var tz = ''
      try {
        tz = Intl.DateTimeFormat().resolvedOptions().timeZone || ''
      } catch {}
      var headers = { 'X-Maki-Language': lang }
      var bootHeaders = tz ? { 'X-Maki-Language': lang, 'X-Maki-TimeZone': tz } : headers
      var preload = {
        init: fetch('/initialize.json', { cache: 'no-cache' }),
        bootstrap: null,
        home: null,
        library: null,
        discover: null,
        series: null,
        reader: null,
      }
      if (!isAuthRoute && !signedOut) {
        preload.bootstrap = fetch('/api/v1/bootstrap', { credentials: 'same-origin', headers: bootHeaders })
        if (effectivePath === '/' || effectivePath === '/home' || effectivePath === '/home/') {
          preload.home = fetch('/api/v1/home/bundle', { credentials: 'same-origin', headers: headers })
        } else if (
          effectivePath === '/library' ||
          effectivePath === '/library/' ||
          effectivePath === '/library/archived' ||
          effectivePath === '/library/archived/'
        ) {
          preload.library = fetch('/api/v1/library/bundle', { credentials: 'same-origin', headers: headers })
        } else if (effectivePath === '/discover' || effectivePath === '/discover/') {
          preload.discover = fetch('/api/v1/recommendations/discover/browse', { credentials: 'same-origin', headers: headers })
        } else if (seriesMatch) {
          preload.series = {
            id: Number(seriesMatch[1]),
            promise: fetch('/api/v1/series/' + seriesMatch[1] + '/page', { credentials: 'same-origin', headers: headers }),
          }
        } else if (readerMatch) {
          preload.reader = {
            id: Number(readerMatch[1]),
            promise: fetch('/api/v1/reader/chapter/' + readerMatch[1], { credentials: 'same-origin', headers: headers }).catch(function () {
              return null
            }),
          }
        }
      }
      window.__makiPreload = preload
    }
  } catch {}
})()
