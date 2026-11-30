// Qural — «Удаление программ»: список установленного, удаление своим установщиком программы, потом остатки.
(() => {
  const $ = (id) => document.getElementById('un-' + id);
  const send = (m) => Q.send('uninst', m);
  const esc = (s) => String(s ?? '').replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]);
  function bytes(n) {
    if (!(n > 0)) return '';
    if (n < 1e6) return Math.max(1, Math.round(n / 1e3)) + ' КБ';
    if (n < 1e9) return (n / 1e6).toFixed(n < 1e7 ? 1 : 0) + ' МБ';
    return (n / 1e9).toFixed(1) + ' ГБ';
  }
  const dateKey = (d) => (d ? d.split('.').reverse().join('') : '');

  let progs = [], icons = {}, filter = 'all', sort = 'name', query = '', state = { phase: 'idle' }, lastError = '';

  // ---------- список ----------
  const SORTS = [{ value: 'name', label: 'По названию' }, { value: 'size', label: 'По размеру' }, { value: 'date', label: 'По дате установки' }];
  function renderList() {
    $('sort').textContent = SORTS.find((s) => s.value === sort).label;
    const q = query.trim().toLowerCase();
    let list = progs.filter((p) => (filter === 'all' || (filter === 'store') === !!p.store) &&
      (!q || p.name.toLowerCase().includes(q) || (p.publisher || '').toLowerCase().includes(q)));
    if (sort === 'size') list = list.slice().sort((a, b) => b.bytes - a.bytes);
    else if (sort === 'date') list = list.slice().sort((a, b) => dateKey(b.date).localeCompare(dateKey(a.date)));
    const busy = state.phase === 'running' || state.phase === 'scanning' || state.phase === 'cleaning';
    $('sub').textContent = progs.length ? `${progs.length} установлено · программа удаляется своим установщиком, потом Qural находит и убирает остатки` : 'Программа удаляется своим установщиком, потом Qural находит и убирает остатки';
    if (!list.length) { $('list').innerHTML = `<p class="gw-sub qr-un-empty">${progs.length ? 'Ничего не нашлось' : 'Загружаю список…'}</p>`; return; }
    $('list').innerHTML = list.map((p) => `
      <div class="qr-un-row" data-id="${esc(p.id)}">
        <span class="qr-un-ic" data-ic="${esc(p.id)}">${icons[p.id] || p.icon ? `<img src="${icons[p.id] || p.icon}" alt="">` : `<span class="qr-icon">${esc(p.name.slice(0, 1).toUpperCase())}</span>`}</span>
        <span class="qr-un-name"><b>${esc(p.name)}</b><small>${esc([p.publisher, p.version, p.date].filter(Boolean).join(' · '))}${p.store ? ' <span class="gw-chip gray">Store</span>' : ''}</small></span>
        <span class="qr-un-size">${bytes(p.bytes)}</span>
        <button class="gw-pill" data-remove="${esc(p.id)}"${busy ? ' disabled' : ''}>Удалить</button>
      </div>`).join('');
  }

  $('search').addEventListener('input', (e) => { query = e.target.value; renderList(); });
  $('tabs').addEventListener('click', (e) => {
    const b = e.target.closest('button[data-f]'); if (!b) return;
    filter = b.dataset.f;
    $('tabs').querySelectorAll('button').forEach((x) => x.classList.toggle('on', x === b));
    GW.seg($('tabs')); renderList();
  });
  $('sort').onclick = () => GW.menu($('sort'), SORTS.map((s) => ({ ...s, on: s.value === sort })), (v) => { sort = v; renderList(); });
  $('refresh').onclick = () => send({ type: 'list' });

  // ---------- «Удалить» ----------
  let asked = null;
  $('list').addEventListener('click', (e) => {
    const b = e.target.closest('[data-remove]'); if (!b) return;
    asked = progs.find((p) => p.id === b.dataset.remove); if (!asked) return;
    $('askTitle').textContent = `Удалить «${asked.name}»?`;
    $('askText').textContent = asked.store
      ? 'Windows удалит приложение вместе с его данными.'
      : 'Запустится удаление самой программы — следуйте её окну. Когда оно закончится, Qural найдёт оставшиеся папки, ярлыки и записи реестра и покажет их списком: удалите то, что не нужно.';
    GW.sheet($('askSheet'));
  });
  $('askGo').onclick = () => { GW.sheet.close($('askSheet')); if (asked) send({ type: 'remove', id: asked.id }); };

  // ---------- ход удаления и остатки ----------
  const KIND = {
    dir: '<path d="M2 4.5a1 1 0 011-1h3l1.5 1.5H13a1 1 0 011 1V12a1 1 0 01-1 1H3a1 1 0 01-1-1z"/>',
    file: '<path d="M4 2h5l3 3v9H4z"/><path d="M9 2v3h3"/>',
    reg: '<rect x="2" y="2" width="5" height="5" rx="1"/><rect x="9" y="2" width="5" height="5" rx="1"/><rect x="2" y="9" width="5" height="5" rx="1"/><rect x="9" y="9" width="5" height="5" rx="1"/>',
    run: '<path d="M5 3l8 5-8 5z"/>',
  };
  const KIND_NAME = { dir: 'Папка', file: 'Ярлык', reg: 'Реестр', run: 'Автозапуск' };
  const kindIc = (k) => `<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round">${KIND[k] || KIND.file}</svg>`;
  const picked = () => [...$('flow').querySelectorAll('[data-item]')].filter((c) => c.checked).map((c) => +c.dataset.item);

  function renderFlow() {
    const s = state, f = $('flow'), name = s.prog ? `«${esc(s.prog.name)}»` : '';
    if (s.error && s.error !== lastError) GW.toast(s.error);
    lastError = s.error || '';
    f.hidden = s.phase === 'idle';
    if (s.phase === 'running') {
      f.innerHTML = `<div class="qr-un-step"><span class="qr-un-spin"></span><div><b>Удаляю ${name}</b><small>${s.prog && s.prog.store ? 'Windows удаляет приложение…' : 'Следуйте окну программы удаления — Qural ждёт, пока она закончит.'}</small></div>
        ${s.prog && s.prog.store ? '' : '<button class="gw-pill" id="un-stopWait">Перестать ждать</button>'}</div>`;
      const sw = $('stopWait'); if (sw) sw.onclick = () => send({ type: 'stopWait' });
    } else if (s.phase === 'scanning') {
      f.innerHTML = `<div class="qr-un-step"><span class="qr-un-spin"></span><div><b>Ищу остатки ${name}</b><small>Папки, ярлыки, записи реестра и автозапуск</small></div></div>`;
    } else if (s.phase === 'cleaning') {
      f.innerHTML = `<div class="qr-un-step"><span class="qr-un-spin"></span><div><b>Удаляю остатки ${name}</b><small>Если понадобятся права администратора, Windows спросит один раз</small></div></div>`;
    } else if (s.phase === 'found') {
      const total = s.items.reduce((x, i) => x + (i.bytes || 0), 0);
      f.innerHTML = `
        <div class="qr-un-head"><div><b>Остатки ${name}</b><small>Найдено ${s.items.length}${total ? ' · ' + bytes(total) : ''}. Отмечено то, что точно от этой программы; похожее проверьте сами.</small></div></div>
        <div class="qr-un-items">${s.items.map((it, i) => `
          <label class="qr-un-item"><input type="checkbox" class="qr-un-ck" data-item="${i}"${it.exact ? ' checked' : ''}>
            <span class="qr-un-kind" title="${KIND_NAME[it.kind] || ''}">${kindIc(it.kind)}</span>
            <span class="qr-un-path"><b>${esc(it.label)}</b><small>${KIND_NAME[it.kind] || ''}${it.exact ? '' : ' · похоже по названию'}</small></span>
            <span class="qr-un-size">${bytes(it.bytes)}</span></label>`).join('')}</div>
        <div class="gw-row qr-un-acts"><button class="gw-pill" id="un-keep">Оставить всё</button><button class="gw-btn main" id="un-clean">Удалить выбранное</button></div>`;
      const upd = () => { const n = picked().length; $('clean').disabled = !n; $('clean').textContent = n ? `Удалить выбранное (${n})` : 'Удалить выбранное'; };
      f.querySelectorAll('[data-item]').forEach((c) => c.addEventListener('change', upd)); upd();
      $('keep').onclick = () => send({ type: 'dismiss' });
      $('clean').onclick = askClean;
    } else if (s.phase === 'done') {
      const r = s.result || { done: 0, freed: 0, failed: [] };
      const none = !s.items.length;
      f.innerHTML = `
        <div class="qr-un-head"><div><b>${name} удалена</b><small>${none ? 'Остатков не нашлось — всё чисто.' : `Удалено ${r.done}${r.freed ? ' · освобождено ' + bytes(r.freed) : ''}`}</small></div></div>
        ${r.failed && r.failed.length ? `<p class="qr-un-warn">Не удалось удалить (занято или нет доступа):</p><ul class="qr-un-sel">${r.failed.map((x) => `<li>${esc(x)}</li>`).join('')}</ul>` : ''}
        <div class="gw-row qr-un-acts">${r.backup ? '<button class="gw-pill" id="un-backup">Резервная копия реестра</button>' : ''}<button class="gw-btn main" id="un-ok">Готово</button></div>`;
      const b = $('backup'); if (b) b.onclick = () => send({ type: 'openBackup' });
      $('ok').onclick = () => send({ type: 'dismiss' });
    }
    renderList();
  }

  function askClean() {
    const idx = picked(); if (!idx.length) return;
    const sel = idx.map((i) => state.items[i]);
    const total = sel.reduce((x, i) => x + (i.bytes || 0), 0);
    $('cleanTitle').textContent = `Удалить насовсем ${sel.length}${total ? ' · ' + bytes(total) : ''}?`;
    $('cleanList').innerHTML = sel.map((i) => `<li><span>${esc(KIND_NAME[i.kind] || '')}</span> ${esc(i.label)}${i.bytes ? ' · ' + bytes(i.bytes) : ''}</li>`).join('');
    $('cleanGo').onclick = () => { GW.sheet.close($('cleanSheet')); send({ type: 'clean', idx }); };
    GW.sheet($('cleanSheet'));
  }

  document.querySelectorAll('#un-askSheet [data-close], #un-cleanSheet [data-close]').forEach((b) => {
    b.onclick = () => GW.sheet.close(b.closest('.gw-sheet'));
  });

  Q.on('uninst', (m) => {
    if (m.type === 'list') { progs = m.progs || []; renderList(); }
    else if (m.type === 'loading') { if (!progs.length) renderList(); }
    else if (m.type === 'icons') {
      Object.assign(icons, m.icons || {});
      for (const id in m.icons || {}) {
        const el = $('list').querySelector(`[data-ic="${CSS.escape(id)}"]`);
        if (el) el.innerHTML = `<img src="${m.icons[id]}" alt="">`;
      }
    }
    else if (m.type === 'state') { state = m; renderFlow(); }
    else if (m.type === 'toast') GW.toast(m.text);
  });
  renderList();
})();
