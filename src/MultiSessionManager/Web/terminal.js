// WebView2 하나 안에 세션마다 xterm 인스턴스를 하나씩 두고, 1·2·4칸으로 나눠 보여 준다.
// 호스트(C#)와는 JSON 메시지로만 이야기한다.
//   호스트 → 여기: create · layout · title · out · exit · dispose
//   여기 → 호스트: ready · in · resize · focus · ratios · command · paneAction
(() => {
  'use strict';

  const TerminalCtor = window.Terminal.Terminal || window.Terminal;
  const FitCtor = window.FitAddon.FitAddon || window.FitAddon;
  const Unicode11Ctor = window.Unicode11Addon.Unicode11Addon || window.Unicode11Addon;

  // 화면 글자. 언어는 호스트가 주소(?lang=)로 알려 준다. 앱 쪽 표는 Localization/Strings.cs 에 있다.
  const TEXT = {
    ko: { emptyPane: '왼쪽 목록에서 세션을 고르면 이 칸에 열립니다.', emptyPage: '왼쪽에서 세션을 만들거나 고르세요.',
          restart: '다시 시작', stop: '멈추기', more: '더 보기', newResult: '새 결과' },
    en: { emptyPane: 'Pick a session from the list to open it in this pane.', emptyPage: 'Create or pick a session on the left.',
          restart: 'Restart', stop: 'Stop', more: 'More', newResult: 'New result' },
  };
  const lang = new URLSearchParams(location.search).get('lang') === 'en' ? 'en' : 'ko';
  const text = (key) => TEXT[lang][key];
  document.documentElement.lang = lang;

  const GUTTER = 1; // 보이는 선의 굵기. 잡는 자리는 CSS 에서 넓힌다.
  const panesEl = document.getElementById('panes');
  const emptyEl = document.getElementById('empty');
  emptyEl.textContent = text('emptyPage');
  // CSS 의 '새 결과' 표시도 언어를 따른다.
  document.documentElement.style.setProperty('--new-result', JSON.stringify(text('newResult')));
  const gutterV = document.createElement('div');
  gutterV.className = 'gutter gutter-v';
  const gutterH = document.createElement('div');
  gutterH.className = 'gutter gutter-h';
  panesEl.append(gutterV, gutterH);

  const terms = new Map();
  const timings = {}; // 세션별 첫 출력이 도착한 시각(페이지 로드 기준 ms)
  const placeholders = [];
  let layout = { mode: 1, slots: [], focus: 0, col: 0.5, row: 0.5 };

  const post = (msg) => window.chrome.webview.postMessage(msg);

  // 칸 밖(빈 칸 · 칸막이)에 파일을 놓아도 WebView 가 그 파일로 이동하지 않게 막는다.
  for (const type of ['dragover', 'drop']) {
    window.addEventListener(type, (e) => {
      if (e.dataTransfer && Array.from(e.dataTransfer.types || []).includes('Files')) e.preventDefault();
    });
  }

  // 칸 번호 → 격자 위치. 열·행 사이의 2번 트랙은 칸막이 자리다.
  const AREA = [
    { col: 1, row: 1 },
    { col: 3, row: 1 },
    { col: 1, row: 3 },
    { col: 3, row: 3 },
  ];

  function create(id) {
    if (terms.has(id)) return terms.get(id);

    const pane = document.createElement('div');
    pane.className = 'pane';
    pane.dataset.session = id; // E2E 시험이 칸을 세션으로 찾는다
    const head = document.createElement('div');
    head.className = 'pane-head';
    const titleEl = document.createElement('span');
    titleEl.className = 'pane-title';
    const statusEl = document.createElement('span');
    statusEl.className = 'pane-status';
    // 칸 머리 단추. 누르면 호스트가 이 세션을 고른 뒤 같은 동작(목록 머리 단추 · 메뉴)을 한다.
    const actions = document.createElement('span');
    actions.className = 'pane-actions';
    for (const [action, glyph] of [['restart', '\uE768'], ['stop', '\uE71A'], ['more', '\uE712']]) {
      const b = document.createElement('button');
      b.textContent = glyph;
      b.title = text(action);
      b.setAttribute('aria-label', text(action));
      b.addEventListener('click', (e) => {
        e.stopPropagation();
        post({ t: 'paneAction', id, action });
      });
      actions.appendChild(b);
    }
    head.append(titleEl, statusEl, actions);
    const host = document.createElement('div');
    host.className = 'term';
    pane.append(head, host);
    panesEl.appendChild(pane);

    const term = new TerminalCtor({
      // Cascadia 에는 한글 글리프가 없어서 D2Coding·맑은 고딕으로 넘어간다.
      fontFamily: '"Cascadia Mono", "D2Coding", "Malgun Gothic", Consolas, monospace',
      fontSize: 14,
      scrollback: 5000,
      cursorBlink: true,
      allowProposedApi: true,
      theme: { background: '#1e1e1e', foreground: '#d4d4d4' },
    });
    const fit = new FitCtor();
    term.loadAddon(fit);
    term.loadAddon(new Unicode11Ctor());
    // 한글·이모지 폭을 Claude Code(Node)와 같은 유니코드 11 기준으로 센다. 어긋나면 커서가 밀린다.
    term.unicode.activeVersion = '11';
    term.open(host);

    term.onData((data) => post({ t: 'in', id, data }));

    // OSC 52: CLI 가 "이 글을 클립보드에 넣어 달라" 고 보내는 신호. Claude Code 전체 화면 모드에서
    // 마우스로 고른 글자는 이 길로 온다. 쓰기만 받고, 클립보드를 읽어 가려는 요청(?)은 무시한다.
    term.parser.registerOscHandler(52, (data) => {
      const semi = data.indexOf(';');
      const payload = semi >= 0 ? data.slice(semi + 1) : data;
      if (!payload || payload === '?') return true;
      try {
        const bytes = Uint8Array.from(atob(payload), (c) => c.charCodeAt(0));
        const text = new TextDecoder('utf-8').decode(bytes);
        if (text) post({ t: 'copy', text });
      } catch { /* base64 가 아니면 버린다 */ }
      return true;
    });

    // 오른쪽 단추: 골라 둔 글자가 있으면 복사, 없으면 붙여넣기(Windows Terminal 과 같다).
    host.addEventListener('contextmenu', (e) => {
      e.preventDefault();
      if (term.hasSelection()) {
        post({ t: 'copy', text: term.getSelection() });
        term.clearSelection();
      } else {
        post({ t: 'pasteRequest', id });
      }
      term.focus();
    });
    term.onResize(({ cols, rows }) => queueResize(id, cols, rows));

    // 글자를 골라 둔 상태의 Ctrl+C 는 복사로, 아니면 그대로 CLI 에 보내 작업을 멈추게 한다.
    term.attachCustomKeyEventHandler((e) => {
      // 터미널에 포커스가 있으면 키가 WPF 창까지 가지 않는다. 앱 단축키는 여기서 가로채 호스트로 보낸다.
      if (e.type === 'keydown' && e.ctrlKey && e.altKey && !e.shiftKey && ['Digit1', 'Digit2', 'Digit4'].includes(e.code)) {
        post({ t: 'command', name: 'layout' + e.code.slice(5) });
        return false;
      }
      if (e.type === 'keydown' && e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'KeyT') {
        post({ t: 'command', name: 'new' });
        return false;
      }
      if (e.type === 'keydown' && e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'KeyP') {
        post({ t: 'command', name: 'palette' });
        return false;
      }
      // xterm 은 Shift+Enter 도 Enter 와 같은 \r 로 보내 CLI 가 바로 제출해 버린다.
      // VS Code 터미널에서 Claude Code 가 쓰는 것과 같이 ESC + Enter 를 보낸다. Claude · Codex · agy 모두 줄 바꿈으로 읽는다.
      // 한글 조합 중(isComposing)에는 IME 에 맡긴다.
      if (e.key === 'Enter' && e.shiftKey && !e.ctrlKey && !e.altKey && !e.metaKey && !e.isComposing) {
        if (e.type === 'keydown') post({ t: 'in', id, data: '\x1b\r' });
        return false;
      }
      // 골라 둔 글자 복사: Ctrl+C(골라 둔 것이 있을 때) · Ctrl+Shift+C · Ctrl+Insert.
      // 브라우저 클립보드(navigator.clipboard)는 WebView 안에서 조용히 실패할 때가 있어 호스트(WPF)가 넣는다.
      const copyKey = e.ctrlKey && !e.altKey && ((e.code === 'KeyC' && (e.shiftKey || term.hasSelection())) || (!e.shiftKey && e.code === 'Insert'));
      if (copyKey) {
        if (e.type === 'keydown' && term.hasSelection()) {
          post({ t: 'copy', text: term.getSelection() });
          term.clearSelection();
        }
        return false;
      }
      // Ctrl+Shift+V · Shift+Insert 붙여넣기. Ctrl+V 는 브라우저 붙여넣기로 그대로 둔다.
      if ((e.ctrlKey && e.shiftKey && !e.altKey && e.code === 'KeyV') || (e.shiftKey && !e.ctrlKey && !e.altKey && e.code === 'Insert')) {
        if (e.type === 'keydown') post({ t: 'pasteRequest', id });
        return false;
      }
      return true;
    });

    // 파일을 끌어다 놓으면 경로를 입력한다. 페이지는 전체 경로를 모르니 파일 객체를 호스트로 넘기고,
    // 호스트가 경로를 읽어 이 세션의 입력으로 보낸다.
    const hasFiles = (e) => e.dataTransfer && Array.from(e.dataTransfer.types || []).includes('Files');
    pane.addEventListener('dragover', (e) => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = 'copy';
      pane.classList.add('drop-target');
    });
    pane.addEventListener('dragleave', (e) => {
      if (!pane.contains(e.relatedTarget)) pane.classList.remove('drop-target');
    });
    pane.addEventListener('drop', (e) => {
      pane.classList.remove('drop-target');
      if (!hasFiles(e) || e.dataTransfer.files.length === 0) return;
      e.preventDefault();
      window.chrome.webview.postMessageWithAdditionalObjects({ t: 'drop', id }, e.dataTransfer.files);
      const slot = layout.slots.indexOf(id);
      if (slot >= 0 && slot !== layout.focus) post({ t: 'focus', slot });
      term.focus();
    });

    // 칸을 누르면 그 칸이 포커스를 받는다. 호스트는 왼쪽 목록 선택을 맞춘다.
    pane.addEventListener('mousedown', () => {
      const slot = layout.slots.indexOf(id);
      if (slot >= 0 && slot !== layout.focus) post({ t: 'focus', slot });
    }, true);

    const entry = { term, fit, pane, titleEl, statusEl, lastSent: '' };
    terms.set(id, entry);
    return entry;
  }

  // 칸막이를 끄는 동안 크기 알림이 수십 번 나간다. ConPTY 가 그때마다 Claude 화면을 다시 그리게 하지 않도록
  // 마지막 크기만 80ms 뒤에 보낸다.
  const resizeTimers = new Map();
  function queueResize(id, cols, rows, force = false) {
    clearTimeout(resizeTimers.get(id));
    resizeTimers.set(id, setTimeout(() => {
      const entry = terms.get(id);
      const key = `${cols}x${rows}`;
      if (!entry || (!force && entry.lastSent === key)) return;
      entry.lastSent = key;
      post({ t: 'resize', id, cols, rows });
    }, 80));
  }

  function placeholder(slot) {
    if (!placeholders[slot]) {
      const el = document.createElement('div');
      el.className = 'slot-empty';
      el.textContent = text('emptyPane');
      el.addEventListener('mousedown', () => post({ t: 'focus', slot }));
      panesEl.appendChild(el);
      placeholders[slot] = el;
    }
    return placeholders[slot];
  }

  function applyLayout() {
    const { mode, slots, focus, col, row } = layout;
    const twoCols = mode >= 2;
    const twoRows = mode === 4;
    panesEl.style.gridTemplateColumns = twoCols ? `${col}fr ${GUTTER}px ${1 - col}fr` : '1fr';
    panesEl.style.gridTemplateRows = twoRows ? `${row}fr ${GUTTER}px ${1 - row}fr` : '1fr';
    gutterV.style.display = twoCols ? 'block' : 'none';
    gutterH.style.display = twoRows ? 'block' : 'none';

    for (const entry of terms.values()) entry.pane.classList.remove('visible', 'focused', 'active');
    placeholders.forEach((el) => el && el.classList.remove('visible', 'focused', 'active'));

    slots.forEach((id, i) => {
      const area = AREA[i];
      const el = id && terms.has(id) ? terms.get(id).pane : placeholder(i);
      el.style.gridColumn = String(area.col);
      el.style.gridRow = String(area.row);
      el.classList.add('visible');
      el.classList.toggle('focused', mode > 1 && i === focus);
      el.classList.toggle('active', i === focus);
    });

    emptyEl.classList.toggle('hidden', slots.some((id) => id && terms.has(id)) || mode > 1);
    // display 가 바뀐 칸은 다음 프레임에야 크기를 잴 수 있다.
    requestAnimationFrame(() => {
      for (const id of slots) {
        const entry = id && terms.get(id);
        if (!entry) continue;
        entry.fit.fit();
        // 크기가 그대로면 onResize 가 안 불리므로 한 번은 직접 알린다. 호스트는 이걸 보고 프로세스를 띄운다.
        queueResize(id, entry.term.cols, entry.term.rows, true);
      }
      const focused = slots[focus] && terms.get(slots[focus]);
      if (focused) focused.term.focus();
    });
  }

  function fitVisible() {
    for (const id of layout.slots) {
      const entry = id && terms.get(id);
      if (entry) entry.fit.fit();
    }
  }

  // 칸막이 끌기. 비율은 놓을 때 호스트에 알려 저장한다.
  function dragGutter(gutter, axis) {
    gutter.addEventListener('pointerdown', (e) => {
      e.preventDefault();
      gutter.setPointerCapture(e.pointerId);
      document.body.classList.add(axis === 'col' ? 'dragging-col' : 'dragging-row');
      const rect = panesEl.getBoundingClientRect();
      const move = (ev) => {
        const ratio = axis === 'col'
          ? (ev.clientX - rect.left) / rect.width
          : (ev.clientY - rect.top) / rect.height;
        layout[axis] = Math.min(0.85, Math.max(0.15, ratio));
        panesEl.style[axis === 'col' ? 'gridTemplateColumns' : 'gridTemplateRows'] =
          `${layout[axis]}fr ${GUTTER}px ${1 - layout[axis]}fr`;
        fitVisible();
      };
      const up = () => {
        gutter.removeEventListener('pointermove', move);
        gutter.removeEventListener('pointerup', up);
        document.body.classList.remove('dragging-col', 'dragging-row');
        post({ t: 'ratios', col: layout.col, row: layout.row });
      };
      gutter.addEventListener('pointermove', move);
      gutter.addEventListener('pointerup', up);
    });
  }
  dragGutter(gutterV, 'col');
  dragGutter(gutterH, 'row');

  function dispose(id) {
    const entry = terms.get(id);
    if (!entry) return;
    entry.term.dispose();
    entry.pane.remove();
    terms.delete(id);
  }

  window.chrome.webview.addEventListener('message', (e) => {
    const m = e.data;
    switch (m.t) {
      case 'create': create(m.id); break;
      case 'layout':
        layout = { mode: m.mode, slots: m.slots, focus: m.focus, col: m.col, row: m.row };
        applyLayout();
        break;
      case 'title': {
        const entry = terms.get(m.id);
        if (entry) {
          entry.titleEl.textContent = m.title;
          entry.statusEl.textContent = m.status;
          // 색은 목록의 상태 점과 같은 규칙(working · waiting · needs-input · failed · running · idle)
          entry.statusEl.dataset.activity = m.activity || 'idle';
          entry.pane.classList.toggle('attention', !!m.attention);
        }
        break;
      }
      case 'out': {
        const entry = terms.get(m.id);
        if (entry) {
          if (!timings[m.id]) timings[m.id] = Math.round(performance.now());
          entry.term.write(m.data);
        }
        break;
      }
      case 'exit': {
        const entry = terms.get(m.id);
        if (entry) entry.term.write(`\r\n\x1b[90m[${m.text}]\x1b[0m\r\n`);
        break;
      }
      case 'paste': {
        // term.paste 는 CLI 가 켠 bracketed paste 를 지키고 줄바꿈을 \r 로 맞춘다.
        const entry = terms.get(m.id);
        if (entry && m.text) entry.term.paste(m.text);
        break;
      }
      case 'dispose': dispose(m.id); break;
    }
  });

  new ResizeObserver(fitVisible).observe(panesEl);

  // E2E 시험용 읽기 창구. 칸 배치와 각 터미널의 크기·화면 내용을 들여다본다(쓰기 기능은 없다).
  window.__msm = {
    layout: () => ({ ...layout }),
    firstOutputMs: () => ({ ...timings }),
    snapshot: () => layout.slots.map((id) => {
      const entry = id && terms.get(id);
      if (!entry) return { id, empty: true };
      const buf = entry.term.buffer.active;
      const lines = [];
      for (let y = 0; y < buf.length; y++) lines.push(buf.getLine(y)?.translateToString(true) ?? '');
      const rule = lines.map((l) => l.trim()).filter((l) => /^─{10,}$/.test(l)).map((l) => l.length);
      const tail = lines.filter((l) => l.trim()).slice(-12);
      return { id, cols: entry.term.cols, rows: entry.term.rows, ruleWidth: rule.length ? rule[rule.length - 1] : null, tail };
    }),
    // 세션 하나의 버퍼 전체(화면에 없어도). 지나간 줄까지 찾아야 할 때 쓴다.
    text: (id) => {
      const entry = terms.get(id);
      if (!entry) return null;
      const buf = entry.term.buffer.active;
      const lines = [];
      for (let y = 0; y < buf.length; y++) lines.push(buf.getLine(y)?.translateToString(true) ?? '');
      return lines.join('\n');
    },
    // 세션 하나의 마지막 n 줄(뒤쪽 빈 줄 뺌). Slack 알림 · 보기에 쓴다.
    tail: (id, n) => {
      const entry = terms.get(id);
      if (!entry) return null;
      const buf = entry.term.buffer.active;
      let end = buf.length;
      while (end > 0 && !(buf.getLine(end - 1)?.translateToString(true) ?? '').trim()) end--;
      const lines = [];
      for (let y = Math.max(0, end - n); y < end; y++) lines.push(buf.getLine(y)?.translateToString(true) ?? '');
      return lines.join('\n');
    },
  };

  post({ t: 'ready', ms: Math.round(performance.now()) });
})();
