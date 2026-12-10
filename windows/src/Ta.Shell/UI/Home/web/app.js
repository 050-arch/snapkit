'use strict';
// snapkit 主界面。和程序之间只有一种往来：call(请求) → 结果；程序主动说话走 { event }。
const $ = (id) => document.getElementById(id);
const host = window.chrome.webview;
const waiting = new Map();
let nextId = 1;

function call(type, data = {}) {
  return new Promise((resolve, reject) => {
    const id = nextId++;
    waiting.set(id, { resolve, reject });
    host.postMessage({ id, type, data });
  });
}

host.addEventListener('message', ({ data: m }) => {
  if (m.event === 'changed') { refresh(); return; }
  if (m.event === 'hidden') { stopRecording(); return; }
  if (m.event === 'show') { page = m.page; refresh(true); return; }
  const wait = waiting.get(m.id);
  waiting.delete(m.id);
  if (wait) m.error === undefined ? wait.resolve(m.result) : wait.reject(new Error(m.error));
});

const tell = (text, bad) => {
  $('toast').textContent = text;
  $('toast').className = bad ? 'on bad' : 'on';
  clearTimeout(tell.timer);
  tell.timer = setTimeout(() => { $('toast').className = ''; }, bad ? 5000 : 2000);
};
const tryIt = (promise, done) => promise.then((r) => { if (done) tell(done); return r; }, (e) => { tell(e.message, true); });
const el = (html) => { const t = document.createElement('template'); t.innerHTML = html.trim(); return t.content.firstElementChild; };
const icon = (name) => `<svg class="i" aria-hidden="true"><use href="#i-${name}"/></svg>`;

let items = [];
let settings = {};
let hotKeys = { items: [] };
let models = { items: [], presets: [] };
let page = 'home';
let current = null;   // 选中的那张
let query = '';
let panel = null;     // 右边的文字栏：{ type, title, text, busy, real }

async function refresh(jump) {
  const state = await tryIt(call('state'));
  if (!state) return;
  const newest = items[0] && items[0].id;
  takeState(state);

  // 有新截的就跳过去看它；正在看的那张没了也回到最新。
  const fresh = items[0] && items[0].id !== newest;
  if (jump || fresh || !items.some((i) => i.id === current)) {
    current = items[0] ? items[0].id : null;
    panel = null;
  }
  // 后台有新截图时别重画设置页，免得正在填的东西没了。
  if (jump || page === 'home') render();
}

function takeState(state) {
  ({ items, settings, hotKeys, models } = state);
  document.querySelectorAll('.shortcut').forEach((k) => { k.textContent = mainKeys().join(' '); });
}

function render() {
  document.querySelectorAll('nav button').forEach((b) =>
    b.dataset.page === page ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current'));
  $('searchBox').classList.toggle('off', page !== 'home' || !items.length);
  ({ home: renderHome, what: renderWhat, settings: renderSettings })[page]();
}

// ── 截图 ──────────────────────────────────────────────

function found() {
  const q = query.trim().toLowerCase();
  return q ? items.filter((i) => i.text && i.text.toLowerCase().includes(q)) : items;
}

function renderHome() {
  const main = $('main');
  if (!items.length) {
    main.replaceChildren(el('<div class="hello"><div class="keys">' + caps(mainKeys()) + '</div><div><h1>按一下，开始截图</h1><p>截过的图都会留在这里，随时回来找</p></div><button class="link">没反应？可能和微信的快捷键撞了，换一个</button></div>'));
    main.querySelector('.link').onclick = () => openSettings('keys');
    return;
  }

  const list = found();
  const item = list.find((i) => i.id === current) || list[0];
  const old = main.querySelector('.strip');
  const scrolled = old ? old.scrollLeft : 0;
  main.replaceChildren(stage(item), dock(item), strip(list, item));
  main.querySelector('.strip').scrollLeft = scrolled;
}

function stage(item) {
  const box = el('<div class="stage"></div>');
  if (!item) return box;

  const pic = el('<div class="pic"></div>');
  if (item.kind === 'video') {
    const video = el('<video controls preload="metadata"></video>');
    video.src = item.url;
    pic.append(video);
  } else {
    const img = new Image();
    img.alt = '选中的截图';
    img.onload = () => pic.classList.toggle('tall', img.naturalHeight > img.naturalWidth * 1.8);
    img.src = item.url;
    pic.append(img);
  }
  box.append(pic);

  if (panel) {
    const side = el(`<aside><h2><span></span><button aria-label="关闭">${icon('close')}</button></h2><pre></pre><button class="blue">复制文字</button></aside>`);
    side.classList.toggle('busy', panel.busy);
    side.querySelector('span').textContent = panel.title;
    side.querySelector('pre').textContent = panel.text;
    side.querySelector('h2 button').onclick = () => { panel = null; render(); };
    const copy = side.querySelector('.blue');
    copy.hidden = !panel.real;
    copy.onclick = () => tryIt(call('copyText', { text: panel.text }), '文字已复制');
    if (panel.failed && panel.text.includes('AI 模型')) side.append(button('去接上 AI', () => openSettings('models'), 'blue'));
    box.append(side);
  }
  return box;
}

function dock(item) {
  const row = el('<div class="dockrow"><div class="dock" role="toolbar" aria-label="对这张图做什么"></div></div>');
  if (!item) {
    row.style.visibility = 'hidden';
    return row;
  }

  const bar = row.firstElementChild;
  const id = item.id;
  const add = (name, label, run, cls) => {
    const b = el(`<button class="${cls || ''}">${icon(name)}${cls === 'sq' ? '' : label}</button>`);
    if (cls === 'sq') { b.setAttribute('aria-label', label); b.title = label; }
    b.onclick = run;
    bar.append(b);
    return b;
  };
  const reader = (name, label, type, title, busy, none) =>
    add(name, label, () => read(id, type, title, busy, none)).setAttribute('aria-pressed', String(!!panel && panel.type === type));

  add('copy', '复制', () => tryIt(call('copy', { id }), item.kind === 'video' ? '视频复制好了，去粘贴吧' : '复制好了，去粘贴吧'), 'main');
  if (item.kind === 'video') {
    add('folder', '打开文件夹', () => tryIt(call('reveal', { id })), 'sq');
    return row;
  }

  add('pen', '标注', () => tryIt(call('annotate', { id })));
  reader('text', '取字', 'text', '图里的字', '正在认字…', '没有认出文字');
  add('pin', '钉图', () => tryIt(call('pin', { id }), '钉在屏幕最上面了'));
  reader('tr', '翻译', 'translate', '译文', '正在翻译…', '没有认出可以翻译的文字');

  const menu = el(`<div class="menu" role="menu" hidden><button role="menuitem">${icon('ai')}AI 识图</button><button role="menuitem">${icon('folder')}打开文件夹</button></div>`);
  const more = add('more', '更多', () => toggle(menu, more), 'sq');
  more.id = 'more';
  menu.children[0].onclick = () => { toggle(menu, more); tryIt(call('vision', { id })); };
  menu.children[1].onclick = () => { toggle(menu, more); tryIt(call('reveal', { id })); };
  bar.append(menu);
  return row;
}

async function read(id, type, title, busy, none) {
  if (panel && panel.type === type) { panel = null; render(); return; }
  const mine = panel = { type, title, text: busy, busy: true };
  render();
  try {
    const text = await call(type, { id });
    mine.text = text || none;
    mine.real = !!text;
  } catch (e) {
    mine.text = e.message;
    mine.failed = true;
  }
  mine.busy = false;
  if (panel === mine && page === 'home') render();
}

function strip(list, item) {
  const box = el('<section class="strip" aria-label="最近的截图和录屏"></section>');
  if (!list.length) {
    const p = el('<p></p>');
    p.textContent = `没有找到含“${query.trim()}”的截图`;
    box.append(p);
  }

  list.forEach((i) => {
    const b = el(`<button class="thumb" aria-pressed="${i === item}"><span></span></button>`);
    const media = i.kind === 'video' ? el('<video preload="metadata" muted tabindex="-1"></video>') : el('<img loading="lazy" alt="">');
    media.src = i.kind === 'video' ? `${i.url}#t=0.1` : i.url;
    b.firstElementChild.append(media);
    if (i.kind === 'video') b.firstElementChild.append(el(`<i>${icon('play')}</i>`));
    b.append(i.when);
    b.title = i.size;
    b.onclick = () => { current = i.id; panel = null; render(); };
    box.append(b);
  });
  box.onwheel = (e) => { if (!e.deltaX) { box.scrollLeft += e.deltaY; e.preventDefault(); } };
  return box;
}

// ── 能做什么 ──────────────────────────────────────────

const abilities = [
  ['rect', '方框', '把重点框起来。'],
  ['oval', '圆圈', '把重点圈起来。'],
  ['arrow', '箭头', '指给别人看。'],
  ['pen', '画笔', '想怎么画就怎么画。'],
  ['mosaic', '马赛克', '手机号、名字这些不想给人看的，涂掉。'],
  ['type', '写字', '直接在图上写，支持中文输入法。'],
  ['smile', '表情', '贴个表情，可以拖到任何地方。'],
  null,
  ['tr', '翻译', '一行对一行地翻，排版不乱。要先在设置里填好 AI 模型。'],
  ['text', '取字', '把图里的字变成能复制的文字，换行和大小写都和原图一样。'],
  ['ai', 'AI 识图', '让 AI 看这张图，告诉你里面是什么。要先在设置里填好 AI 模型。'],
  ['screen', '截全屏', '整个屏幕，直接复制好。'],
  ['long', '长截图', '一屏装不下的网页、聊天记录，往下滚着截，拼成一张。'],
  ['rec', '录屏', '录成视频，带电脑声音。再按一次截图快捷键就结束，直接能粘贴。'],
  null,
  ['undo', '撤销', '画错了，退回一步。也可以按 Ctrl Z。'],
  ['save', '保存', '存成文件，同时也复制好了。'],
  ['pin', '钉图', '让图一直浮在最上面，对照着干活。'],
  ['done', '完成', '复制好，去任何地方粘贴。按回车也一样。'],
];
let showing = -1;

function renderWhat() {
  const a = abilities[showing];
  const one = a
    ? el(`<div class="one"><div class="big">${icon(a[0])}</div><h1>${a[1]}</h1><p>${a[2]}</p></div>`)
    : el('<div class="one"><h1>截完图，会出现这条工具栏</h1><p>点一下图标，看它能做什么</p></div>');
  const row = el('<div class="dockrow"><div class="dock tools" role="toolbar" aria-label="截图工具栏"></div></div>');
  abilities.forEach((x, n) => {
    if (!x) { row.firstElementChild.append(el('<span class="gap"></span>')); return; }
    const b = el(`<button class="sq" aria-label="${x[1]}" title="${x[1]}" aria-pressed="${n === showing}">${icon(x[0])}</button>`);
    b.onclick = () => { showing = n; render(); };
    row.firstElementChild.append(b);
  });
  $('main').replaceChildren(one, row, el('<p class="foot">截过的图都留在“截图”那一页，还能搜图里的字</p>'));
}

// ── 设置 ──────────────────────────────────────────────

const tabs = [['general', '常规'], ['keys', '快捷键'], ['models', 'AI 模型']];
let tab = 'general';

function renderSettings() {
  const old = $('main').querySelector('.settings');
  const top = old && old.dataset.tab === tab ? old.scrollTop : 0;
  const box = el(`<div class="settings" data-tab="${tab}"><div class="sheet"><div class="tabs" role="tablist" aria-label="设置"></div><div class="card" role="tabpanel"></div></div></div>`);
  tabs.forEach(([id, label]) => {
    const b = el(`<button role="tab" aria-selected="${id === tab}">${label}</button>`);
    b.onclick = () => { tab = id; editing = null; stopRecording(); render(); };
    box.querySelector('.tabs').append(b);
  });
  ({ general: generalTab, keys: keysTab, models: modelsTab })[tab](box.querySelector('.card'));
  $('main').replaceChildren(box);
  box.scrollTop = top;
}

const button = (label, run, cls = 'plain') => {
  const b = el(`<button class="${cls}" type="button"></button>`);
  b.textContent = label;
  b.onclick = run;
  return b;
};

function addRow(card, title, detail, ...controls) {
  const r = el('<div class="row"><div><b></b></div></div>');
  r.querySelector('b').textContent = title;
  if (detail) {
    const s = el('<small></small>');
    s.textContent = detail;
    r.firstElementChild.append(s);
  }
  r.append(...controls);
  card.append(r);
  return r;
}

function group(...children) {
  const g = el('<div class="btns"></div>');
  g.append(...children);
  return g;
}

const adopt = (state) => { if (state) { takeState(state); render(); } };

function generalTab(card) {
  const set = async (key, value) => adopt(await tryIt(call('set', { key, value: String(value) })));
  const toggleRow = (title, detail, key) => {
    const s = el(`<button class="sw" role="switch" aria-checked="${settings[key]}"></button>`);
    s.setAttribute('aria-label', title);
    s.onclick = () => set(key, !settings[key]);
    addRow(card, title, detail, s);
  };

  addRow(card, '文件存在哪', settings.folder
    ? `${settings.folder} 里的“截图”和“录屏”`
    : `截图在 ${settings.screenshots}，录屏在 ${settings.recordings}`, group(
    button('看截图', () => tryIt(call('openFolder', { kind: 'screenshots' }))),
    button('看录屏', () => tryIt(call('openFolder', { kind: 'recordings' }))),
    button('换位置', changeFolder)));

  toggleRow('留住每一张截图', '只存在这台电脑上。关掉后，复制过的图就找不回来了', 'saveHistory');
  const keep = el('<select aria-label="最多留多少张"><option value="200">最近 200 张</option><option value="500">最近 500 张</option><option value="1000">最近 1000 张</option><option value="0">全部留着</option></select>');
  keep.value = String(settings.historyKeep);
  keep.onchange = () => set('historyKeep', keep.value);
  addRow(card, '最多留多少', '超过后自动删掉最早的；录屏和你自己保存的图不会删', keep);
  toggleRow('开机自动启动', '登录 Windows 后在右下角安静待着', 'launchAtLogin');
  toggleRow('录屏时录电脑声音', '电脑里正在放的声音', 'recordSystemAudio');
  toggleRow('录屏时录麦克风', '你说的话；最好戴耳机，免得有回声', 'recordMicrophone');
  addRow(card, '翻译成什么语言、取字怎么认', '这些细节在另一个窗口里', button('打开', () => tryIt(call('advanced'))));
}

// ── 设置：快捷键 ──

let recording = null;   // 正在录哪个动作的新键
let moreKeys = false;

const caps = (keys) => keys.map((k) => `<kbd>${k}</kbd>`).join('');
const mainKeys = () => hotKeys.items.length ? hotKeys.items[0].keys : [];

function startRecording(action) {
  recording = action;
  call('recordHotKey', { on: true });
  clearTimeout(startRecording.timer);
  startRecording.timer = setTimeout(stopRecording, 14000);
  render();
}

function stopRecording() {
  if (!recording) return;
  recording = null;
  clearTimeout(startRecording.timer);
  call('recordHotKey', { on: false });
  if (page === 'settings') render();
}

function keysTab(card) {
  const [main, ...rest] = hotKeys.items;
  const hero = el(`<div class="keyhero"><button class="caps" aria-label="改截图快捷键"></button><h1>${recording === main.action ? '按下新的快捷键' : '按一下，开始截图'}</h1><p></p></div>`);
  const cap = hero.querySelector('.caps');
  cap.innerHTML = recording === main.action ? '<kbd class="wait">…</kbd>' : caps(main.keys);
  cap.onclick = () => startRecording(main.action);
  const p = hero.querySelector('p');
  if (recording === main.action) {
    p.textContent = '要是按了没反应，就是被别的软件占用了。按 Esc 不改了';
  } else if (hotKeys.blocked) {
    p.textContent = '它现在被别的软件占用了，按了没反应，换一个吧';
    p.className = 'bad';
  }
  if (recording !== main.action) {
    const bar = group(button('换一个', () => startRecording(main.action), 'blue'));
    if (!main.isDefault) bar.append(button('改回 Alt A', () => changeKey(main.action, 0)));
    hero.append(bar);
  }
  card.append(hero);

  if (!moreKeys && !rest.some((r) => r.keys.length)) {
    card.append(button('给别的截法也设一个', () => { moreKeys = true; render(); }, 'link'));
    card.lastElementChild.classList.add('center');
    return;
  }

  rest.forEach((r) => {
    if (recording === r.action) {
      addRow(card, r.name, '', el('<span class="hint">按下新的快捷键，没反应就是被占用了，Esc 不改了</span>'));
    } else if (r.keys.length) {
      addRow(card, r.name, '', el(`<span class="mini">${caps(r.keys)}</span>`), group(
        button('换', () => startRecording(r.action)), button('去掉', () => changeKey(r.action, 0))));
    } else {
      addRow(card, r.name, '', button('设一个', () => startRecording(r.action)));
    }
  });
}

async function changeKey(action, vk, held = {}) {
  recording = null;
  clearTimeout(startRecording.timer);
  const state = await tryIt(call('setHotKey', { action, vk, control: !!held.ctrlKey, alt: !!held.altKey, shift: !!held.shiftKey, win: !!held.metaKey }), '改好了');
  if (!state) call('recordHotKey', { on: false });
  adopt(state);
  if (!state) render();
}

window.addEventListener('keydown', (e) => {
  if (!recording) return;
  e.preventDefault();
  e.stopImmediatePropagation();
  if (e.key === 'Escape') { stopRecording(); return; }
  if (['Control', 'Alt', 'Shift', 'Meta'].includes(e.key)) return;
  // 开着中文输入法时 keyCode 是 229，字母数字按键位认。
  const m = /^(?:Key|Digit)(.)$/.exec(e.code);
  changeKey(recording, m ? m[1].charCodeAt(0) : e.keyCode, e);
}, true);
window.addEventListener('blur', stopRecording);

// ── 设置：AI 模型 ──

let editing = null;   // 正在填的那一套；null = 看列表

function modelsTab(card) {
  if (editing || !models.items.length) { modelForm(card); return; }

  models.items.forEach((m) => {
    const inUse = m.forVision && m.forTranslation ? '正在用' : m.forVision ? '识图在用' : m.forTranslation ? '翻译在用' : '';
    const state = !m.hasKey ? '还没填 Key' : m.verified ? '' : '还没连通过';
    const controls = group();
    if (!(m.forVision && m.forTranslation)) controls.append(button('改用这个', async () => adopt(await tryIt(call('useModel', { id: m.id }), '换好了'))));
    controls.append(button('修改', () => { editing = { ...m }; render(); }));
    const r = addRow(card, m.name, [m.vision, m.text].filter((x, n, all) => x && all.indexOf(x) === n).join('、'), controls);
    [[inUse, 'tag'], [state, 'tag warn']].forEach(([label, cls]) => {
      if (!label) return;
      const t = el(`<span class="${cls}"></span>`);
      t.textContent = label;
      r.querySelector('b').append(t);
    });
  });
  const add = button('再加一个', () => { editing = {}; render(); }, 'link');
  add.classList.add('center');
  card.append(add);
}

function modelForm(card) {
  const draft = editing || (editing = {});
  const fresh = !draft.id;
  const presets = models.presets.some((p) => p.id === draft.preset) || !draft.preset
    ? models.presets : [...models.presets, { id: draft.preset, title: draft.name, url: draft.url, vision: draft.vision, text: draft.text }];
  if (!draft.preset) {
    const first = presets[0];
    Object.assign(draft, { preset: first.id, vision: first.vision, text: first.text, url: first.url });
  }

  const form = el(`<form class="form" autocomplete="off">
    <h1></h1><p class="lead">截图会发给你选的这家来处理。Key 加密存在这台电脑上</p>
    <label>用哪家<select name="preset"></select></label>
    <label class="url">服务地址<input name="url" spellcheck="false" placeholder="https://"></label>
    <label>API Key<span class="with"><input name="key" type="password" spellcheck="false" autocomplete="new-password"><button type="button" class="link getkey">去拿 Key</button></span></label>
    <div class="two"><label>看图用的模型<input name="vision" spellcheck="false" placeholder="模型名"></label><label>翻译用的模型<input name="text" spellcheck="false" placeholder="模型名"></label></div>
    <p class="result" role="status"></p>
    <div class="btns"></div></form>`);
  form.querySelector('h1').textContent = fresh ? '接上 AI，就能翻译和识图' : draft.name;
  const f = form.elements;
  presets.forEach((p) => { const o = el('<option></option>'); o.value = p.id; o.textContent = p.title; f.preset.append(o); });

  const fill = () => {
    const p = presets.find((x) => x.id === draft.preset);
    f.preset.value = draft.preset;
    f.url.value = draft.url || '';
    f.vision.value = draft.vision || '';
    f.text.value = draft.text || '';
    f.key.value = draft.key || '';
    form.querySelector('.url').hidden = !p.needsUrl;
    form.querySelector('.getkey').hidden = !p.keyPage;
    f.key.placeholder = draft.hasKey ? '已经存好了，不换就空着' : '粘贴到这里';
  };
  f.preset.onchange = () => {
    const p = presets.find((x) => x.id === f.preset.value);
    Object.assign(draft, { preset: p.id, vision: p.vision, text: p.text, url: p.url, key: '', hasKey: false });
    fill();
  };
  ['url', 'vision', 'text', 'key'].forEach((n) => { f[n].oninput = () => { draft[n] = f[n].value; }; });
  form.querySelector('.getkey').onclick = () => tryIt(call('keyPage', { preset: draft.preset }));

  const result = form.querySelector('.result');
  const save = el('<button class="blue" type="submit">保存并试一下</button>');
  const bar = form.querySelector('.btns');
  bar.append(save);
  if (models.items.length) bar.append(button('返回', () => { editing = null; render(); }));
  if (!fresh) bar.append(button('删掉', () => ask(`删掉“${draft.name}”？`, '存着的 API Key 也会一起删掉', [
    ['不删', () => {}],
    ['删掉', async () => { const s = await tryIt(call('deleteModel', { id: draft.id }), '删掉了'); if (s) { editing = null; adopt(s); } }],
  ])));

  form.onsubmit = async (e) => {
    e.preventDefault();
    save.disabled = true;
    result.className = 'result';
    result.textContent = '正在试，可能要十几秒…';
    try {
      const r = await call('saveModel', { id: draft.id || '', preset: draft.preset, url: draft.url || '', key: draft.key || '', vision: draft.vision || '', text: draft.text || '' });
      Object.assign(draft, { id: r.id, key: '', hasKey: true });
      const state = await call('state');
      takeState(state);
      if (editing !== draft) return;
      if (r.ok) {
        editing = null;
        tell('接通了，可以用了');
        if (page === 'settings') render();
        return;
      }
      f.key.value = '';
      f.key.placeholder = '已经存好了，不换就空着';
      throw new Error(`存好了，但没接通。${r.message}`);
    } catch (error) {
      result.textContent = error.message;
      result.className = 'result bad';
      save.disabled = false;
    }
  };

  fill();
  card.append(form);
}

async function changeFolder() {
  const path = await tryIt(call('pickFolder'));
  if (!path) return;
  ask('原来的截图和录屏也搬过去吗？', `以后都存到 ${path}`, [
    ['不搬', () => apply(false)],
    ['一起搬过去', () => apply(true)],
  ]);

  async function apply(move) {
    const r = await tryIt(call('setFolder', { path, move }));
    if (!r) return;
    tell(r.moved ? `换好了，搬了 ${r.moved} 个文件` : '换好了');
    refresh(true);
  }
}

function ask(title, text, choices) {
  const d = $('dialog');
  d.replaceChildren(el('<h2></h2>'), el('<p></p>'), el('<div class="btns"></div>'));
  d.children[0].textContent = title;
  d.children[1].textContent = text;
  choices.forEach(([label, run], n) => {
    const b = el(`<button class="${n === choices.length - 1 ? 'blue' : 'plain'}"></button>`);
    b.textContent = label;
    b.onclick = () => { d.close(); run(); };
    d.children[2].append(b);
  });
  d.showModal();
}

// ── 顶栏和键盘 ────────────────────────────────────────

function openSettings(which) {
  page = 'settings';
  tab = which;
  editing = null;
  render();
}

function toggle(menu, button) {
  menu.hidden = !menu.hidden;
  button.setAttribute('aria-expanded', String(!menu.hidden));
}

document.querySelectorAll('nav button').forEach((b) => { b.onclick = () => { stopRecording(); editing = null; page = b.dataset.page; render(); }; });
$('shoot').onclick = () => tryIt(call('capture', { mode: 'interactive' }));
$('shootMore').onclick = () => toggle($('shootMenu'), $('shootMore'));
$('shootMenu').onclick = (e) => {
  const b = e.target.closest('button');
  if (!b) return;
  toggle($('shootMenu'), $('shootMore'));
  tryIt(call('capture', { mode: b.dataset.capture }));
};
document.addEventListener('pointerdown', (e) => {
  document.querySelectorAll('.menu:not([hidden])').forEach((m) => { if (!m.parentElement.contains(e.target)) m.hidden = true; });
});
$('search').oninput = (e) => { query = e.target.value; panel = null; render(); };
document.addEventListener('keydown', (e) => {
  if (page !== 'home' || e.target.matches('input')) return;
  if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
    const list = found();
    const at = Math.max(0, list.findIndex((i) => i.id === current));
    const next = list[at + (e.key === 'ArrowRight' ? 1 : -1)];
    if (!next) return;
    current = next.id;
    panel = null;
    render();
    document.querySelector('.thumb[aria-pressed=true]').scrollIntoView({ inline: 'center', block: 'nearest' });
  } else if (e.key === 'c' && e.ctrlKey && !String(getSelection())) {
    const b = document.querySelector('.dock .main');
    if (b) b.click();
  }
});
document.addEventListener('dragstart', (e) => e.preventDefault());

page = ['home', 'what', 'settings'].find((p) => `#${p}` === location.hash) || 'home';
refresh();
