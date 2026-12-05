// Bank-style account view, shared by every screen that shows money:
//   • tenants: dashboard "My account" card and the Profile page
//   • admins:  the account modal opened from Billing, Users and the dashboard
//
// Everything is drawn from one server response (/api/my/account or
// /api/admin/users/{id}/account): a balance summary plus every charge, payment and
// correction with the running balance after it. The browser never recomputes a balance,
// so all screens show the same numbers.

(function injectAccountStyles() {
    if (document.getElementById('acct-styles')) return;
    const css = `
    /* Clean & neutral: a white card; only the amount and the status label carry colour. */
    .acct-hero { border-radius:16px; background:#fff; border:1px solid var(--line,#e6e8ee);
                 color:var(--ink,#1e2330); padding:1.1rem 1.25rem 1rem; box-shadow:0 1px 2px rgba(16,24,40,.04); }
    .acct-hero .lbl   { font-size:.7rem; letter-spacing:.09em; text-transform:uppercase; color:var(--muted,#6b7280); font-weight:700; }
    .acct-hero .amt   { font-size:2.2rem; font-weight:800; line-height:1.05; font-variant-numeric:tabular-nums; }
    .acct-hero.owes .amt    { color:var(--owe,#dc2626); }
    .acct-hero.credit .amt  { color:var(--credit,#059669); }
    .acct-hero.settled .amt { color:var(--ink,#1e2330); }
    .acct-hero .state { display:inline-block; font-size:.72rem; font-weight:700; padding:.2rem .6rem;
                        border-radius:20px; vertical-align:middle; white-space:nowrap; }
    .acct-hero.owes .state    { background:var(--owe-50,#fee2e2); color:var(--owe-700,#b91c1c); }
    .acct-hero.credit .state  { background:var(--credit-50,#ecfdf5); color:var(--credit-700,#047857); }
    .acct-hero.settled .state { background:#f1f2f6; color:#4b5563; }
    .acct-hero .sub   { font-size:.84rem; color:var(--muted,#6b7280); }
    .acct-hero .meta  { border-top:1px solid var(--line-soft,#f1f2f6); margin-top:.8rem; padding-top:.65rem;
                        display:flex; flex-wrap:wrap; gap:.35rem 1.25rem; font-size:.8rem; color:var(--muted,#6b7280); }
    .acct-hero .meta b { color:var(--ink,#1e2330); font-variant-numeric: tabular-nums; }
    .acct-hero .chip-overdue { background:var(--warn-50,#fff7ed); color:var(--warn-700,#c2410c); font-weight:700;
                               border-radius:20px; padding:.1rem .55rem; font-size:.75rem; }
    .acct-hero .actions { margin-top:.85rem; display:flex; gap:.5rem; flex-wrap:wrap; }
    .acct-hero .actions .btn { background:var(--accent-50,#eef2ff); border:1px solid var(--accent-100,#e0e7ff);
                               color:var(--accent-600,#4338ca); font-size:.84rem; padding:.4rem .9rem; }
    .acct-hero .actions .btn:hover { background:var(--accent-100,#e0e7ff); }
    .acct-hero .actions .btn.primary { background:var(--accent,#4f46e5); color:#fff; border-color:var(--accent,#4f46e5); }
    .acct-hero .actions .btn.primary:hover { background:var(--accent-600,#4338ca); }

    .acct-toolbar { display:flex; justify-content:space-between; align-items:center; gap:.5rem;
                    flex-wrap:wrap; margin:1rem 0 .4rem; }
    .acct-pills { display:inline-flex; background:#eef0f4; border-radius:10px; padding:3px; }
    .acct-pills button { border:0; background:transparent; font-size:.8rem; font-weight:600; color:#555;
                         padding:.3rem .75rem; border-radius:8px; }
    .acct-pills button.on { background:#fff; color:#111; box-shadow:0 1px 3px rgba(0,0,0,.1); }

    .acct-list { border:1px solid var(--line,#e6e8ee); border-radius:14px; background:#fff; overflow:hidden; }
    .acct-day  { font-size:.72rem; font-weight:700; letter-spacing:.05em; text-transform:uppercase;
                 color:#7a8090; background:#f7f8fb; padding:.45rem .9rem; border-top:1px solid #eef0f4; }
    .acct-day:first-child { border-top:0; }
    .acct-row  { display:flex; align-items:center; gap:.75rem; padding:.65rem .9rem; border-top:1px solid #f1f2f6; }
    .acct-day + .acct-row { border-top:0; }
    .acct-ico  { width:38px; height:38px; border-radius:12px; flex-shrink:0;
                 display:flex; align-items:center; justify-content:center; }
    .acct-ico svg { width:20px; height:20px; }
    .acct-ico.washer { background: var(--washer-50, #eef2ff); color: var(--washer-500, #4f46e5); }
    .acct-ico.dryer  { background: var(--dryer-50, #fff3e0);  color: var(--dryer-500, #c64f00); }
    .acct-ico.pay    { background:var(--credit-50,#ecfdf5); color:var(--credit,#059669); }
    .acct-ico.fix    { background:#f3f4f6; color:#4b5563; }
    .acct-main { flex:1; min-width:0; }
    .acct-title { font-weight:600; font-size:.9rem; line-height:1.2; }
    .acct-desc  { font-size:.78rem; color:#7a8090; overflow:hidden; display:-webkit-box;
                  -webkit-line-clamp:2; -webkit-box-orient:vertical; }
    .acct-right { text-align:right; flex-shrink:0; font-variant-numeric: tabular-nums; }
    .acct-amt   { font-weight:700; font-size:.95rem; }
    .acct-amt.out { color:#1f2329; }
    .acct-amt.in  { color:var(--credit,#059669); }
    .acct-amt.neg { color:var(--owe,#dc2626); }
    .acct-bal   { font-size:.72rem; color:#9aa0ad; }
    .acct-del   { border:0; background:transparent; color:#b0b5c0; padding:.25rem; border-radius:8px; margin-left:-.2rem; }
    .acct-del:hover { color:var(--owe,#dc2626); background:var(--owe-50,#fee2e2); }
    .acct-rep   { border:0; background:none; padding:0; font-size:.72rem; color:var(--muted,#6b7280);
                  text-decoration:underline; text-underline-offset:2px; }
    .acct-rep:hover { color:var(--owe,#dc2626); }
    .acct-flag  { display:inline-block; font-size:.68rem; font-weight:700; color:var(--warn-700,#c2410c);
                  background:var(--warn-50,#fff7ed); border-radius:10px; padding:0 .4rem; white-space:nowrap; }
    .acct-more  { display:block; width:100%; border:0; border-top:1px solid #f1f2f6; background:#fafbfd;
                  font-size:.82rem; font-weight:600; color:var(--accent,#4f46e5); padding:.55rem; }
    .acct-period { display:flex; justify-content:space-between; flex-wrap:wrap; gap:.25rem 1rem;
                   font-size:.8rem; color:#555; background:#f7f8fb; border:1px solid #e6e8ee;
                   border-radius:12px; padding:.55rem .9rem; margin-top:.5rem; font-variant-numeric: tabular-nums; }
    .acct-empty { text-align:center; color:#8a90a0; padding:2rem 1rem; font-size:.88rem; }

    .acct-form { border:1px solid #e6e8ee; border-radius:14px; padding:1rem; background:#fbfcfe; margin-top:1rem; }
    .acct-form h6 { font-weight:700; margin-bottom:.75rem; }
    .acct-choice { display:flex; gap:.5rem; flex-wrap:wrap; margin-bottom:.75rem; }
    .acct-choice label { flex:1 1 13rem; border:1.5px solid #dfe2ea; border-radius:12px; padding:.55rem .75rem;
                         cursor:pointer; font-size:.84rem; background:#fff; }
    .acct-choice input { margin-right:.4rem; }
    .acct-choice label:has(input:checked) { border-color:var(--accent,#4f46e5); background:var(--accent-50,#eef2ff); }
    .acct-choice small { display:block; color:#7a8090; margin-left:1.3rem; }
    `;
    const el = document.createElement('style');
    el.id = 'acct-styles';
    el.textContent = css;
    document.head.appendChild(el);
})();

const Acct = (() => {
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c =>
        ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const eur    = v => '€' + Math.abs(v).toFixed(2);
    const signed = v => (v > 0.0049 ? '+' : v < -0.0049 ? '−' : '') + eur(v);
    const monthOf  = iso => iso.slice(0, 7);   // UTC month, same as the admin month view
    const fmtMonth = m => new Date(m + '-02T12:00:00').toLocaleString('default', { month: 'long', year: 'numeric' });
    const fmtTime  = d => d.toLocaleTimeString('default', { hour: '2-digit', minute: '2-digit' });
    const fmtShort = d => d.toLocaleDateString('default', { day: 'numeric', month: 'short', year: 'numeric' });
    const dayKey   = d => `${d.getFullYear()}-${d.getMonth()}-${d.getDate()}`;
    function fmtDay(d) {
        const today = new Date(); const y = new Date(); y.setDate(today.getDate() - 1);
        if (dayKey(d) === dayKey(today)) return 'Today';
        if (dayKey(d) === dayKey(y))     return 'Yesterday';
        return d.toLocaleDateString('default', { weekday: 'short', day: 'numeric', month: 'long', year: 'numeric' });
    }
    function fmtDur(min) {
        const m = Math.round(min || 0), h = Math.floor(m / 60);
        return h > 0 ? `${h}h ${String(m % 60).padStart(2, '0')}m` : `${m} min`;
    }
    function balWord(b) {
        if (b >  0.001) return `${eur(b)} owed`;
        if (b < -0.001) return `${eur(b)} credit`;
        return 'settled';
    }

    const ICON = {
        washer: '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="2" width="18" height="20" rx="3"/><circle cx="12" cy="13" r="5"/><path d="M7 6h.01M10 6h.01"/></svg>',
        dryer:  '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect x="3" y="2" width="18" height="20" rx="3"/><circle cx="12" cy="13" r="5"/><path d="M10 11c1 1 3 1 4 0M10 15c1-1 3-1 4 0"/></svg>',
        pay:    '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M17 7 7 17M7 9v8h8"/></svg>',
        fix:    '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4Z"/></svg>',
        trash:  '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M3 6h18M8 6V4h8v2M19 6l-1 14H6L5 6"/></svg>'
    };

    // ── Balance card ──────────────────────────────────────────────────────
    function heroHtml(view, opts) {
        const s = view.summary, b = s.balance;
        const cls  = b > 0.001 ? 'owes' : b < -0.001 ? 'credit' : 'settled';
        const who  = opts.forTenant;
        const state = b > 0.001 ? (who ? 'You owe' : 'Owes')
                    : b < -0.001 ? 'In credit' : 'All settled';
        const sub = b > 0.001
            ? (who ? 'Please pay your admin — cash or bank transfer' : 'Outstanding across all months')
            : b < -0.001
                ? (who ? 'Paid ahead — this is used for your next cycles' : 'Paid ahead — used for their next cycles')
                : (who ? 'Nothing owed. Thank you!' : 'Nothing owed, nothing in credit');

        // This calendar month at a glance, from the same entries.
        const thisMonth = new Date().toISOString().slice(0, 7);
        const inMonth   = view.entries.filter(e => monthOf(e.date) === thisMonth);
        const sumOf     = k => inMonth.filter(e => e.kind === k).reduce((t, e) => t + e.amount, 0);
        const charged   = -sumOf('charge'), paid = sumOf('payment'), fixed = sumOf('correction');

        const last = s.lastPaymentAt
            ? `<span>Last payment <b>${eur(s.lastPaymentAmount)}</b> · ${fmtShort(new Date(s.lastPaymentAt))}</span>`
            : '<span>No payments yet</span>';
        const overdue = s.overdue > 0.001
            ? `<span class="chip-overdue">${eur(s.overdue)} overdue</span>` : '';
        const actions = opts.admin
            ? `<div class="actions">
                   <button class="btn primary" data-act="pay">Record payment</button>
                   <button class="btn" data-act="fix">Add correction</button>
               </div>` : '';

        return `
        <div class="acct-hero ${cls}">
            <div class="d-flex justify-content-between align-items-start gap-2">
                <div>
                    <div class="lbl">${opts.title ? esc(opts.title) : 'Account balance'}</div>
                    <div class="amt mt-1">${eur(b)}</div>
                    <div class="sub mt-1">${sub}</div>
                </div>
                <span class="state">${state}</span>
            </div>
            <div class="meta">
                <span>${fmtMonth(thisMonth)}: charged <b>${eur(charged)}</b> · paid <b>${eur(paid)}</b>${
                    Math.abs(fixed) > 0.001 ? ` · corrections <b>${signed(fixed)}</b>` : ''}</span>
                ${last}
                ${overdue}
            </div>
            ${actions}
        </div>`;
    }

    // ── One transaction line ──────────────────────────────────────────────
    function rowHtml(e, opts) {
        const d = new Date(e.date);
        let ico, title, desc, amtCls;
        if (e.kind === 'charge') {
            const dryer = e.machine === 'Dryer';
            ico   = `<div class="acct-ico ${dryer ? 'dryer' : 'washer'}">${dryer ? ICON.dryer : ICON.washer}</div>`;
            title = dryer ? 'Dryer' : 'Washer';
            const bits = [fmtTime(d), fmtDur(e.minutes)];
            if (e.kwh > 0.0005) bits.push(`${e.kwh.toFixed(e.kwh < 0.1 ? 3 : 2)} kWh`);
            desc   = bits.join(' · ');
            amtCls = e.amount < 0 ? 'out' : 'in';
        } else if (e.kind === 'payment') {
            ico    = `<div class="acct-ico pay">${ICON.pay}</div>`;
            title  = 'Payment received';
            desc   = [e.notes, e.legacyMonth ? `recorded for ${fmtMonth(e.legacyMonth)}` : null]
                        .filter(Boolean).map(esc).join(' · ') || 'Thank you';
            amtCls = e.amount >= 0 ? 'in' : 'neg';
        } else {
            ico    = `<div class="acct-ico fix">${ICON.fix}</div>`;
            title  = e.amount >= 0 ? 'Correction — credit' : 'Correction — debit';
            desc   = esc(e.notes || '');
            amtCls = e.amount >= 0 ? 'in' : 'neg';
        }
        const del = opts.admin && e.entryId
            ? `<button class="acct-del" title="Delete this entry" data-del="${e.entryId}">${ICON.trash}</button>` : '';
        // Tenants can report a charge they think is wrong; one report per cycle at a time.
        const report = opts.onReport && e.kind === 'charge' && e.recordId
            ? (opts.reported?.has(e.recordId)
                ? '<div><span class="acct-flag">Reported</span></div>'
                : `<div><button class="acct-rep" data-rep="${e.recordId}">Report a problem</button></div>`)
            : '';
        return `
        <div class="acct-row">
            ${ico}
            <div class="acct-main">
                <div class="acct-title">${title}</div>
                <div class="acct-desc" title="${esc(desc.replace(/<[^>]+>/g, ''))}">${desc}</div>
            </div>
            <div class="acct-right">
                <div class="acct-amt ${amtCls}">${signed(e.amount)}</div>
                <div class="acct-bal">${balWord(e.balance)}</div>
                ${report}
            </div>
            ${del}
        </div>`;
    }

    // ── Transactions (newest first, grouped by day) ───────────────────────
    function listHtml(rows, opts, limit) {
        if (!rows.length) return '<div class="acct-list"><div class="acct-empty">No transactions here yet.</div></div>';
        const shown = rows.slice(0, limit);
        let html = '<div class="acct-list">', lastDay = null;
        for (const e of shown) {
            const d = new Date(e.date), k = dayKey(d);
            if (k !== lastDay) { html += `<div class="acct-day">${fmtDay(d)}</div>`; lastDay = k; }
            html += rowHtml(e, opts);
        }
        if (rows.length > shown.length)
            html += `<button class="acct-more" data-more="1">Show ${Math.min(50, rows.length - shown.length)} more</button>`;
        return html + '</div>';
    }

    /**
     * Full account: balance card, filters and the transaction list.
     *   opts.forTenant  wording addressed to the tenant ("You owe")
     *   opts.admin      show Record payment / Add correction and per-entry delete
     *   opts.limit      rows shown before "Show more" (default 50)
     *   opts.compact    no filters (dashboard preview)
     *   opts.title      label above the balance
     *   opts.listOnly   just the transaction list (no balance card, no filters)
     *   opts.onReport(recordId, entry) + opts.reported (Set of recordIds): report links on charges
     *   opts.onAction(act, arg)  'pay' | 'fix' | 'del' (entryId)
     */
    function render(el, view, opts = {}) {
        const st = { view, opts, kind: 'all', month: 'all', limit: opts.limit || 50 };
        el._acct = st;
        paint(el);
        el.onclick = ev => {
            const b = ev.target.closest('button');
            if (!b || !el.contains(b)) return;
            if (b.dataset.act)  opts.onAction?.(b.dataset.act);
            if (b.dataset.del)  opts.onAction?.('del', +b.dataset.del);
            if (b.dataset.rep)  opts.onReport?.(+b.dataset.rep, view.entries.find(e => e.recordId === +b.dataset.rep));
            if (b.dataset.kind) { st.kind = b.dataset.kind; st.limit = opts.limit || 50; paint(el); }
            if (b.dataset.more) { st.limit += 50; paint(el); }
        };
        el.onchange = ev => {
            if (ev.target.matches('.acct-month')) { st.month = ev.target.value; st.limit = opts.limit || 50; paint(el); }
        };
    }

    function paint(el) {
        const { view, opts, kind, month, limit } = el._acct;
        const all = view.entries;                       // oldest first, server running balance
        let html = opts.listOnly ? '' : heroHtml(view, opts);

        if (opts.listOnly) {
            // caller provides its own heading
        } else if (!opts.compact) {
            const months = [...new Set(all.map(e => monthOf(e.date)))].sort().reverse();
            const pill = (k, label) => `<button class="${kind === k ? 'on' : ''}" data-kind="${k}">${label}</button>`;
            html += `
            <div class="acct-toolbar">
                <div class="acct-pills">${pill('all', 'All')}${pill('charges', 'Charges')}${pill('money', 'Payments')}</div>
                <select class="form-select form-select-sm acct-month" style="width:auto;min-width:10.5rem">
                    <option value="all">All months</option>
                    ${months.map(m => `<option value="${m}"${m === month ? ' selected' : ''}>${fmtMonth(m)}</option>`).join('')}
                </select>
            </div>`;
        } else {
            html += '<div class="acct-toolbar"><span class="fw-semibold text-muted" style="font-size:.72rem;letter-spacing:.06em">RECENT ACTIVITY</span></div>';
        }

        let rows = month === 'all' ? all : all.filter(e => monthOf(e.date) === month);
        const inPeriod = rows;
        if (kind === 'charges') rows = rows.filter(e => e.kind === 'charge');
        if (kind === 'money')   rows = rows.filter(e => e.kind !== 'charge');
        html += listHtml(rows.slice().reverse(), opts, limit);

        // A statement period: what the account looked like going in and coming out.
        if (month !== 'all' && inPeriod.length) {
            const first   = all.indexOf(inPeriod[0]);
            const opening = first > 0 ? all[first - 1].balance : 0;
            const closing = inPeriod[inPeriod.length - 1].balance;
            const out = -inPeriod.filter(e => e.amount < 0).reduce((t, e) => t + e.amount, 0);
            const inn =  inPeriod.filter(e => e.amount > 0).reduce((t, e) => t + e.amount, 0);
            html += `<div class="acct-period">
                <span>Opening <b>${balWord(opening)}</b></span>
                <span>Charges <b>−${eur(out)}</b> · Payments <b>+${eur(inn)}</b></span>
                <span>Closing <b>${balWord(closing)}</b></span>
            </div>`;
        }
        el.innerHTML = html;
    }

    // ── Admin: account modal with payment / correction forms ──────────────
    let modal, modalEl, current = null;

    function ensureModal() {
        if (modalEl) return;
        modalEl = document.createElement('div');
        modalEl.className = 'modal fade';
        modalEl.tabIndex = -1;
        modalEl.innerHTML = `
        <div class="modal-dialog modal-lg modal-dialog-scrollable modal-fullscreen-sm-down">
            <div class="modal-content" style="border-radius:18px">
                <div class="modal-header border-0 pb-0">
                    <div>
                        <h5 class="modal-title mb-0" data-x="title">Account</h5>
                        <div class="text-muted small" data-x="subtitle"></div>
                    </div>
                    <button type="button" class="btn-close" data-bs-dismiss="modal"></button>
                </div>
                <div class="modal-body pt-2">
                    <div data-x="toast" class="alert alert-success py-2 small d-none mb-2"></div>
                    <div data-x="form"></div>
                    <div data-x="account" class="mt-2"><div class="acct-empty">Loading…</div></div>
                </div>
            </div>
        </div>`;
        document.body.appendChild(modalEl);
        modal = new bootstrap.Modal(modalEl);
    }

    const $ = k => modalEl.querySelector(`[data-x="${k}"]`);
    const todayIso = () => { const d = new Date(); d.setMinutes(d.getMinutes() - d.getTimezoneOffset()); return d.toISOString().slice(0, 10); };

    async function openAdmin(userId, opts = {}) {
        ensureModal();
        current = { userId, onChange: opts.onChange, view: null };
        $('title').textContent = opts.name || 'Account';
        $('subtitle').textContent = '';
        $('form').innerHTML = '';
        $('toast').classList.add('d-none');
        $('account').innerHTML = '<div class="acct-empty">Loading…</div>';
        modal.show();
        await reload();
        if (opts.startWith) showForm(opts.startWith);
    }

    async function reload() {
        try {
            const resp = await fetch(`/api/admin/users/${current.userId}/account`);
            if (!resp.ok) throw new Error();
            current.view = await resp.json();
            const s = current.view.summary;
            $('title').textContent = s.username;
            const sumOf = k => current.view.entries.filter(e => e.kind === k).reduce((t, e) => t + e.amount, 0);
            const fixed = sumOf('correction');
            $('subtitle').innerHTML = `${esc(s.apartment || 'No apartment')}${s.isArchived ? ' · <span class="badge bg-secondary">moved out</span>' : ''}`
                + ` · ${s.cycleCount} cycles · charged ${eur(s.totalCharged)} · paid ${eur(sumOf('payment'))}`
                + (Math.abs(fixed) > 0.001 ? ` · corrections ${signed(fixed)}` : '');
            render($('account'), current.view, {
                admin: true,
                onAction: (act, id) => act === 'del' ? deleteEntry(id) : showForm(act)
            });
        } catch {
            $('account').innerHTML = '<div class="acct-empty text-danger">Could not load this account.</div>';
        }
    }

    function showForm(kind) {
        const owed = Math.max(0, current.view?.summary.balance ?? 0);
        const f = $('form');
        if (kind === 'pay') {
            f.innerHTML = `
            <div class="acct-form">
                <h6>Record a payment</h6>
                <div class="row g-2">
                    <div class="col-6 col-md-4">
                        <label class="form-label small fw-semibold mb-1">Amount (€)</label>
                        <input class="form-control" data-f="amount" type="number" min="0.01" step="0.01" inputmode="decimal"
                               value="${owed > 0 ? owed.toFixed(2) : ''}" placeholder="0.00">
                    </div>
                    <div class="col-6 col-md-3">
                        <label class="form-label small fw-semibold mb-1">Date received</label>
                        <input class="form-control" data-f="date" type="date" value="${todayIso()}" max="${todayIso()}">
                    </div>
                    <div class="col-12 col-md-5">
                        <label class="form-label small fw-semibold mb-1">Note <span class="text-muted fw-normal">(optional)</span></label>
                        <input class="form-control" data-f="notes" maxlength="200" placeholder="Cash, bank transfer…">
                    </div>
                </div>
                ${owed > 0 ? `<div class="small text-muted mt-2">Pre-filled with the full balance of ${eur(owed)}. Anything above that becomes credit.</div>` : ''}
                <div class="text-danger small mt-2 d-none" data-f="err"></div>
                <div class="d-flex justify-content-end gap-2 mt-3">
                    <button class="btn btn-light" data-f="cancel">Cancel</button>
                    <button class="btn btn-primary" data-f="save">Save payment</button>
                </div>
            </div>`;
        } else {
            f.innerHTML = `
            <div class="acct-form">
                <h6>Add a correction</h6>
                <div class="acct-choice">
                    <label><input type="radio" name="acct-dir" value="1" checked>Credit the tenant
                        <small>They owe less — e.g. a faulty or wrongly billed cycle</small></label>
                    <label><input type="radio" name="acct-dir" value="-1">Debit the tenant
                        <small>They owe more — e.g. a payment recorded by mistake</small></label>
                </div>
                <div class="row g-2">
                    <div class="col-6 col-md-4">
                        <label class="form-label small fw-semibold mb-1">Amount (€)</label>
                        <input class="form-control" data-f="amount" type="number" min="0.01" step="0.01" inputmode="decimal" placeholder="0.00">
                    </div>
                    <div class="col-6 col-md-3">
                        <label class="form-label small fw-semibold mb-1">Date</label>
                        <input class="form-control" data-f="date" type="date" value="${todayIso()}" max="${todayIso()}">
                    </div>
                    <div class="col-12 col-md-5">
                        <label class="form-label small fw-semibold mb-1">Reason <span class="text-danger">*</span></label>
                        <input class="form-control" data-f="notes" maxlength="200" placeholder="Shown on the tenant's statement">
                    </div>
                </div>
                <div class="small text-muted mt-2">To remove a single wrong payment, use the bin icon next to it instead.</div>
                <div class="text-danger small mt-2 d-none" data-f="err"></div>
                <div class="d-flex justify-content-end gap-2 mt-3">
                    <button class="btn btn-light" data-f="cancel">Cancel</button>
                    <button class="btn btn-primary" data-f="save">Save correction</button>
                </div>
            </div>`;
        }
        const q = k => f.querySelector(`[data-f="${k}"]`);
        q('cancel').onclick = () => { f.innerHTML = ''; };
        q('save').onclick = () => saveEntry(kind, q);
        q('amount').focus();
        f.scrollIntoView({ block: 'nearest' });
    }

    async function saveEntry(kind, q) {
        const err = q('err');
        const show = m => { err.textContent = m; err.classList.remove('d-none'); };
        let amount = parseFloat(q('amount').value);
        const notes = q('notes').value.trim();
        if (!(amount > 0)) return show('Enter an amount above €0.00');
        if (kind === 'fix') {
            if (!notes) return show('Give a reason — the tenant sees it on their statement');
            amount *= +modalEl.querySelector('input[name="acct-dir"]:checked').value;
        }
        q('save').disabled = true;
        try {
            const resp = await fetch(`/api/admin/users/${current.userId}/entries`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ kind: kind === 'pay' ? 'payment' : 'correction', amount, date: q('date').value, notes })
            });
            const data = await resp.json().catch(() => ({}));
            if (!resp.ok) { q('save').disabled = false; return show(data.error || 'Could not save'); }
            $('form').innerHTML = '';
            toast(`${kind === 'pay' ? 'Payment' : 'Correction'} of ${signed(amount)} saved. Balance now ${balWord(data.balance)}.`);
            await reload();
            current.onChange?.();
        } catch {
            q('save').disabled = false;
            show('Connection error');
        }
    }

    async function deleteEntry(entryId) {
        const e = current.view.entries.find(x => x.entryId === entryId);
        if (!e) return;
        const what = e.kind === 'payment' ? 'payment' : 'correction';
        const after = current.view.summary.balance + e.amount;
        if (!confirm(`Delete this ${what} of ${signed(e.amount)} from ${fmtShort(new Date(e.date))}?\n\n`
                   + `Balance goes from ${balWord(current.view.summary.balance)} to ${balWord(after)}.\n`
                   + 'Every screen updates. This cannot be undone.')) return;
        const resp = await fetch(`/api/admin/entries/${entryId}`, { method: 'DELETE' });
        if (!resp.ok) { alert('Could not delete the entry'); return; }
        toast(`${what[0].toUpperCase() + what.slice(1)} deleted.`);
        await reload();
        current.onChange?.();
    }

    function toast(msg) {
        const t = $('toast');
        t.textContent = msg;
        t.classList.remove('d-none');
        clearTimeout(t._h);
        t._h = setTimeout(() => t.classList.add('d-none'), 6000);
    }

    return { render, openAdmin, eur, signed, esc, balWord };
})();
