(() => {
  window.__makiReady = true;
  const reduce = matchMedia('(prefers-reduced-motion: reduce)').matches;
  const $ = (s, r = document) => r.querySelector(s);
  const $$ = (s, r = document) => [...r.querySelectorAll(s)];

  // hero eyes follow the pointer, and blink now and then
  const heroEyes = $('#heroMark .eyes');
  if (heroEyes && !reduce) {
    const heroMark = $('#heroMark');
    addEventListener('pointermove', e => {
      const r = heroMark.getBoundingClientRect();
      const dx = e.clientX - (r.left + r.width / 2), dy = e.clientY - (r.top + r.height / 2);
      const d = Math.hypot(dx, dy) || 1, k = Math.min(1, d / 400) * 1.6;
      heroEyes.setAttribute('transform', `translate(${(dx / d * k).toFixed(2)} ${(dy / d * k).toFixed(2)})`);
    }, { passive: true });
    const blink = () => {
      heroEyes.style.transformOrigin = '48px 46px';
      heroEyes.animate([{ transform: 'scaleY(1)' }, { transform: 'scaleY(0.1)' }, { transform: 'scaleY(1)' }], { duration: 180, composite: 'add' });
      setTimeout(blink, 2600 + Math.random() * 3800);
    };
    setTimeout(blink, 2200);
  }

  /* ---------- reveals and counters ---------- */
  const io = new IntersectionObserver(es => es.forEach(e => {
    if (!e.isIntersecting) return;
    e.target.classList.add('in');
    $$('[data-count]', e.target).forEach(countUp);
    io.unobserve(e.target);
  }), { rootMargin: '0px 0px -10% 0px' });
  $$('.reveal').forEach(el => io.observe(el));
  function countUp(el) {
    const end = +el.dataset.count;
    if (reduce) { el.textContent = String(end); return; }
    const t0 = performance.now(), dur = 1100;
    const tick = t => {
      const p = Math.min(1, (t - t0) / dur), v = Math.round(end * (1 - Math.pow(1 - p, 4)));
      el.textContent = String(v);
      if (p < 1) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  }

  /* ---------- running head ---------- */
  const rh = $('#rh'), rhBox = $('.runhead-section');
  let rhCur = '';
  const secs = $$('[data-rh]');
  const setRh = v => {
    if (v === rhCur) return; rhCur = v;
    const [n, t] = v.split('|');
    if (reduce) { rh.innerHTML = `<b>${n}</b> ${t}`; return; }
    rhBox.classList.add('swap');
    setTimeout(() => { rh.innerHTML = `<b>${n}</b> ${t}`; rhBox.classList.remove('swap'); }, 200);
  };

  /* ---------- story ---------- */
  const steps = $$('.step'), panes = $$('.pane'), dots = $$('#stepper button');
  const names = ['Source', 'Schedule', 'Activity', 'Library folder', 'Readers', 'Trackers'];
  let cur = -1, timers = [];
  const clearTimers = () => { timers.forEach(t => clearInterval(t) || clearTimeout(t)); timers = []; };
  const later = (fn, ms) => timers.push(setTimeout(fn, ms));
  const every = (fn, ms) => timers.push(setInterval(fn, ms));

  const pagesEl = $('#pages');
  for (let i = 0; i < 22; i++) pagesEl.appendChild(document.createElement('i'));

  const run = [
    () => {},
    () => { // checks
      const head = $('#tlHead'), rows = $$('#checkLog li');
      if (reduce) { head.style.left = '75%'; rows.forEach(r => r.classList.remove('hidden')); return; }
      rows.forEach(r => r.classList.add('hidden'));
      let p = 0;
      head.style.left = '0%';
      every(() => {
        p = Math.min(78, p + 0.55);
        head.style.left = p + '%';
        rows.forEach(r => { if (p >= +r.dataset.at) r.classList.remove('hidden'); });
        if (p >= 78) clearTimers();
      }, 30);
    },
    () => { // download
      const bar = $('#qBar'), sub = $('#qSub'), pill = $('#qPill'), pg = $$('#pages i');
      const finish = () => {
        bar.classList.add('done'); bar.firstElementChild.style.width = '100%';
        pagesEl.classList.add('done'); pg.forEach(x => x.classList.add('got'));
        sub.textContent = '22 pages, 8.4 MB, saved to Ember Court';
        pill.className = 'pill ok'; pill.innerHTML = '<svg><use href="#i-check"/></svg>Done';
      };
      if (reduce) return finish();
      bar.classList.remove('done'); pagesEl.classList.remove('done'); pg.forEach(x => x.classList.remove('got'));
      pill.className = 'pill info'; pill.textContent = 'Downloading';
      let n = 0;
      every(() => {
        if (n >= 22) { clearTimers(); later(finish, 350); return; }
        pg[n].classList.add('got'); n++;
        bar.firstElementChild.style.width = (n / 22 * 100) + '%';
        sub.textContent = `Page ${n} of 22 from MangaDex`;
      }, 110);
    },
    () => { // packed: open the cbz, type the values
      openCbz(true);
      $$('#xml .caret').forEach(c => c.remove());
      const lines = $$('#xml .ln[data-note]'), note = $('#fieldNote');
      const vals = lines.map(l => l.querySelector('.val'));
      if (reduce) { vals.forEach(v => v.textContent = v.dataset.v); return; }
      vals.forEach(v => v.textContent = '');
      lines.forEach(l => l.classList.remove('hl'));
      let li = 0, ci = 0;
      const caret = document.createElement('span'); caret.className = 'caret';
      every(() => {
        if (li >= vals.length) {
          caret.remove(); clearTimers();
          let k = 0;
          every(() => { // cycle highlights once typing is done
            lines.forEach(l => l.classList.remove('hl'));
            const l = lines[k % lines.length]; l.classList.add('hl'); note.innerHTML = l.dataset.note; k++;
          }, 1700);
          return;
        }
        const v = vals[li];
        lines.forEach(l => l.classList.remove('hl')); lines[li].classList.add('hl');
        note.innerHTML = lines[li].dataset.note;
        v.textContent = v.dataset.v.slice(0, ++ci); v.after(caret);
        if (ci >= v.dataset.v.length) { li++; ci = 0; }
      }, 55);
    },
    () => { // readers fan
      const nodes = $$('#fan .node[data-n]'), paths = $$('#fan path'), line = $('#readerLine');
      const desc = [
        '<b>Maki</b> in the browser, or installed to your phone with chapters saved offline.',
        '<b>Kavita</b> reads the same folder, and its progress merges with Maki\'s.',
        '<b>KOReader</b> over OPDS, with progress sync for chapters read offline.',
        '<b>Panels</b> streams pages over OPDS.',
        '<b>Chunky</b> streams pages over OPDS.',
        '<b>Mihon</b> reads over OPDS or the Komga API, and its backups import into Maki.'
      ];
      let i = 0;
      const show = n => {
        nodes.forEach(x => x.classList.toggle('lit', +x.dataset.n === n));
        paths.forEach(p => p.classList.toggle('lit', +p.dataset.l === n));
        line.innerHTML = desc[n];
      };
      show(0);
      const pick = x => { clearTimers(); show(+x.dataset.n); };
      nodes.forEach(x => { x.onmouseenter = () => pick(x); x.onfocus = () => pick(x); x.onclick = () => pick(x); });
      if (!reduce) every(() => show(i = (i + 1) % 6), 1800);
    },
    () => { // trackers
      const st = $$('#trackers .st');
      const ok = '<span class="pill ok"><svg><use href="#i-check"/></svg>Sent</span>';
      if (reduce) { st.forEach(s => s.innerHTML = ok); return; }
      st.forEach(s => s.innerHTML = '<span class="pill info">Sending</span>');
      st.forEach((s, i) => later(() => { s.innerHTML = ok; }, 500 + i * 420));
    }
  ];

  function activate(i) {
    if (i === cur) return;
    cur = i; clearTimers();
    steps.forEach((s, k) => s.classList.toggle('active', k === i));
    panes.forEach((p, k) => { p.classList.toggle('on', k === i); p.inert = k !== i; });
    dots.forEach((d, k) => {
      d.classList.toggle('done', k < i); d.classList.toggle('cur', k === i);
      if (k === i) d.setAttribute('aria-current', 'step'); else d.removeAttribute('aria-current');
    });
    $('#stepFill').style.width = `calc(${(i / 5) * 100}% * 10 / 12)`;
    $('#stageName').textContent = names[i];
    run[i]();
  }

  const narrowMq = matchMedia('(max-width: 900px)');
  let stepIo;
  const watchSteps = () => {
    stepIo?.disconnect();
    stepIo = new IntersectionObserver(es => {
      es.forEach(e => { if (e.isIntersecting) activate(+e.target.dataset.step); });
    }, { rootMargin: narrowMq.matches ? '-68% 0px -28% 0px' : '-45% 0px -45% 0px' });
    steps.forEach(s => stepIo.observe(s));
  };
  watchSteps();
  narrowMq.addEventListener('change', watchSteps);
  activate(0);
  dots.forEach(d => d.addEventListener('click', () => {
    const s = steps[+d.dataset.go];
    const above = narrowMq.matches && getComputedStyle($('.figure-col')).position === 'sticky' ? $('.runhead').offsetHeight + $('.figure-col').offsetHeight + 16 : innerHeight * 0.35;
    const y = s.getBoundingClientRect().top + scrollY - above;
    scrollTo({ top: y, behavior: reduce ? 'auto' : 'smooth' });
  }));

  const cbzBtn = $('#cbzBtn'), cbzInner = $('#cbzInner');
  function openCbz(v) { cbzBtn.setAttribute('aria-expanded', v); cbzInner.classList.toggle('open', v); }
  cbzBtn.addEventListener('click', () => openCbz(cbzBtn.getAttribute('aria-expanded') !== 'true'));

  // running head follows the section in the middle of the screen
  const rhIo = new IntersectionObserver(es => es.forEach(e => { if (e.isIntersecting) setRh(e.target.dataset.rh); }), { rootMargin: '-30% 0px -60% 0px' });
  secs.forEach(s => rhIo.observe(s));

  /* ---------- tabs ---------- */
  const tabs = $$('[role="tab"]');
  const pick = t => {
    tabs.forEach(x => {
      const on = x === t;
      x.setAttribute('aria-selected', on); x.tabIndex = on ? 0 : -1;
      document.getElementById(x.getAttribute('aria-controls')).hidden = !on;
    });
  };
  pick(tabs[0]);
  tabs.forEach((t, i) => {
    t.addEventListener('click', () => pick(t));
    t.addEventListener('keydown', e => {
      if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
      const n = tabs[(i + (e.key === 'ArrowRight' ? 1 : tabs.length - 1)) % tabs.length];
      pick(n); n.focus();
    });
  });

  /* ---------- lightbox ---------- */
  const lb = $('#lightbox');
  $$('.plate-mount').forEach(b => b.addEventListener('click', e => {
    e.preventDefault();
    $('#lbImg').src = b.dataset.full; $('#lbImg').alt = b.querySelector('img').alt;
    $('#lbCap').textContent = b.dataset.cap;
    lb.showModal();
  }));
  $('#lbClose').addEventListener('click', () => lb.close());
  lb.addEventListener('click', e => { if (e.target === lb) lb.close(); });

  /* ---------- copy, without needing a secure context ---------- */
  $('#copyBtn').addEventListener('click', async () => {
    const text = $('#compose').textContent;
    let ok = false;
    try { if (navigator.clipboard && isSecureContext) { await navigator.clipboard.writeText(text); ok = true; } } catch (_) {}
    if (!ok) {
      const ta = document.createElement('textarea');
      ta.value = text; ta.setAttribute('readonly', ''); ta.style.position = 'fixed'; ta.style.opacity = '0';
      document.body.appendChild(ta); ta.select();
      try { ok = document.execCommand('copy'); } catch (_) {}
      ta.remove();
    }
    const b = $('#copyBtn'), lab = b.querySelector('span');
    b.classList.toggle('copied', ok); lab.textContent = ok ? 'Copied' : 'Select and copy';
    setTimeout(() => { b.classList.remove('copied'); lab.textContent = 'Copy'; }, 1800);
  });
})();
