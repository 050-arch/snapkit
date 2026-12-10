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
let page = 'home';
let current = null;   // 选中的那张
let query = '';
let panel = null;     // 右边的文字栏：{ type, title, text, busy, real }

async function refresh(jump) {
  const state = await tryIt(call('state'));
  if (!state) return;
  const newest = items[0] && items[0].id;
  items = state.items;
  settings = state.settings;

  // 有新截的就跳过去看它；正在看的那张没了也回到最新。
  const fresh = items[0] && items[0].id !== newest;
  if (jump || fresh || !items.some((i) => i.id === current)) {
    current = items[0] ? items[0].id : null;
    panel = null;
  }
  render();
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
    main.replaceChildren(el('<div class="hello"><div class="keys"><kbd>Alt</kbd><kbd>A</kbd></div><div><h1>按一下，开始截图</h1><p>截过的图都会留在这里，随时回来找</p></div><button class="link">没反应？可能和微信的快捷键撞了，换一个</button></div>'));
    main.querySelector('.link').onclick = () => tryIt(call('advanced'));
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
  ['rec', '录屏', '录成视频，带电脑声音。再按一次 Alt A 就结束，直接能粘贴。'],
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

function renderSettings() {
  const card = el('<div class="card"><h1>设置</h1></div>');
  const row = (title, detail, control) => {
    const r = el('<div class="row"><div><b></b><small></small></div></div>');
    r.querySelector('b').textContent = title;
    r.querySelector('small').textContent = detail;
    r.append(control);
    card.append(r);
  };
  const button = (label, run) => { const b = el('<button class="plain"></button>'); b.textContent = label; b.onclick = run; return b; };
  const set = async (key, value) => {
    const state = await tryIt(call('set', { key, value: String(value) }));
    if (state) { settings = state.settings; render(); }
  };
  const toggleRow = (title, detail, key) => {
    const s = el(`<button class="sw" role="switch" aria-checked="${settings[key]}"></button>`);
    s.setAttribute('aria-label', title);
    s.onclick = () => set(key, !settings[key]);
    row(title, detail, s);
  };

  const where = el('<div class="btns"></div>');
  where.append(
    button('看截图', () => tryIt(call('openFolder', { kind: 'screenshots' }))),
    button('看录屏', () => tryIt(call('openFolder', { kind: 'recordings' }))),
    button('换位置', changeFolder));
  row('文件存在哪', settings.folder
    ? `${settings.folder} 里的“截图”和“录屏”`
    : `截图在 ${settings.screenshots}，录屏在 ${settings.recordings}`, where);

  toggleRow('留住每一张截图', '只存在这台电脑上。关掉后，复制过的图就找不回来了', 'saveHistory');
  const keep = el('<select aria-label="最多留多少张"><option value="200">最近 200 张</option><option value="500">最近 500 张</option><option value="1000">最近 1000 张</option><option value="0">全部留着</option></select>');
  keep.value = String(settings.historyKeep);
  keep.onchange = () => set('historyKeep', keep.value);
  row('最多留多少', '超过后自动删掉最早的；录屏和你自己保存的图不会删', keep);
  toggleRow('开机自动启动', '登录 Windows 后在右下角安静待着', 'launchAtLogin');
  toggleRow('录屏时录电脑声音', '电脑里正在放的声音', 'recordSystemAudio');
  toggleRow('录屏时录麦克风', '你说的话；最好戴耳机，免得有回声', 'recordMicrophone');
  row('快捷键、AI 模型、翻译、取字', '这些在另一个窗口里设置', button('打开', () => tryIt(call('advanced'))));

  const old = $('main').querySelector('.settings');
  const top = old ? old.scrollTop : 0;
  const box = el('<div class="settings"></div>');
  box.append(card);
  $('main').replaceChildren(box);
  box.scrollTop = top;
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

function toggle(menu, button) {
  menu.hidden = !menu.hidden;
  button.setAttribute('aria-expanded', String(!menu.hidden));
}

document.querySelectorAll('nav button').forEach((b) => { b.onclick = () => { page = b.dataset.page; render(); }; });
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
