// Shared bank-statement ledger, used by the tenant dashboard and the admin billing page
// so both render an identical statement from /api/*/ledger.
//
// The full ledger is fetched once and filtered in the browser. Filtering never recomputes
// the running balance: the server's balance is cumulative from the very first transaction,
// so a filtered month shows a "balance brought forward" opening row and the real account
// position — exactly how a bank statement reads.

(function injectLedgerStyles() {
    if (document.getElementById('ledger-styles')) return;
    const css = `
        .ledger-scroll { -webkit-overflow-scrolling: touch; }
        .ledger-scroll .ledger-th {
            position: sticky;
            top: 0;
            z-index: 2;
            background: #f1f3f7;
            box-shadow: inset 0 -1px 0 #dee2e6;
            font-size: .72rem;
            text-transform: uppercase;
            letter-spacing: .04em;
            white-space: nowrap;
        }
        .ledger-scroll table { margin-bottom: 0; }
        @media (max-width: 575.98px) {
            .ledger-scroll { max-height: 38vh !important; }
        }`;
    const el = document.createElement('style');
    el.id = 'ledger-styles';
    el.textContent = css;
    document.head.appendChild(el);
})();

const _ledgerState = new WeakMap();

function escLedger(s) {
    return (s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
}

const _eur     = v => '€' + v.toFixed(2);
const _monthOf = iso => iso.slice(0, 7);
const _fmtDate = d => new Date(d).toLocaleDateString('default',
    { day: '2-digit', month: 'short', year: '2-digit' });
const _fmtMonth = m => new Date(m + '-02').toLocaleString('default',
    { month: 'long', year: 'numeric' });

/**
 * Renders the ledger into `el` and wires up the month filter.
 * Defaults to the current month; if the tenant had no activity this month, falls back to
 * their most recent active month so the statement never opens looking empty.
 */
function renderLedgerInto(el, rows, opts) {
    const forTenant = !!(opts && opts.forTenant);

    if (!rows || !rows.length) {
        el.innerHTML = '<div class="text-center text-muted py-3">No transactions yet.</div>';
        return;
    }

    const months  = [...new Set(rows.map(r => _monthOf(r.date)))].sort();
    const thisMon = new Date().toISOString().slice(0, 7);
    const initial = months.includes(thisMon) ? thisMon : months[months.length - 1];

    _ledgerState.set(el, { rows, forTenant, months });
    el.dataset.ledgerMonth = initial;
    _paintLedger(el, initial);
}

function _paintLedger(el, selected) {
    const st = _ledgerState.get(el);
    if (!st) return;
    const { rows, forTenant, months } = st;

    const showAll  = selected === 'all';
    const visible  = showAll ? rows : rows.filter(r => _monthOf(r.date) === selected);

    // Cumulative position is always the final balance of the WHOLE ledger, never of the
    // filtered slice — otherwise a month filter would appear to change what is owed.
    const net   = rows[rows.length - 1].balance;
    const owes  = net >  0.001;
    const inCr  = net < -0.001;
    const color = owes ? '#c62828' : '#1b5e20';

    const headline = owes ? (forTenant ? `You owe ${_eur(net)}` : `${_eur(net)} owed`)
                   : inCr ? `${_eur(Math.abs(net))} in credit`
                          : 'All settled';
    const subtitle = owes
        ? (forTenant ? 'Outstanding across all months — please pay your admin'
                     : 'Outstanding across all months')
        : inCr
            ? (forTenant ? 'Paid ahead — this rolls over to next month'
                         : 'Overpaid — carry forward or refund')
            : 'Nothing owed, nothing in credit';

    const allCharged = rows.reduce((s, r) => s + r.charge, 0);
    const allPaid    = rows.reduce((s, r) => s + r.payment, 0);

    // Opening balance = closing balance of the transaction just before this slice.
    const firstIdx = showAll || !visible.length ? 0 : rows.indexOf(visible[0]);
    const opening  = firstIdx > 0 ? rows[firstIdx - 1].balance : 0;

    const periodCharged = visible.reduce((s, r) => s + r.charge, 0);
    const periodPaid    = visible.reduce((s, r) => s + r.payment, 0);
    const closing       = visible.length ? visible[visible.length - 1].balance : opening;

    const options = [`<option value="all"${showAll ? ' selected' : ''}>All months (${rows.length})</option>`]
        .concat(months.slice().reverse().map(m => {
            const n = rows.filter(r => _monthOf(r.date) === m).length;
            return `<option value="${m}"${m === selected ? ' selected' : ''}>${_fmtMonth(m)} (${n})</option>`;
        })).join('');

    let html = `
        <div class="p-3 rounded text-center mb-3"
             style="background:${owes ? 'rgba(198,40,40,.08)' : 'rgba(27,94,32,.08)'};border:1px solid ${color}40">
            <div class="fw-bold" style="color:${color};font-size:1.5rem;line-height:1.15">${headline}</div>
            <div class="text-muted small mt-1">${subtitle}</div>
            <div class="mt-2 pt-2 small text-muted" style="border-top:1px solid ${color}25">
                All time: charged <strong>${_eur(allCharged)}</strong> ·
                paid <strong>${_eur(allPaid)}</strong> ·
                ${rows.length} transaction${rows.length === 1 ? '' : 's'}
            </div>
        </div>

        <div class="d-flex justify-content-between align-items-center gap-2 mb-1 flex-wrap">
            <span class="fw-semibold text-muted" style="font-size:.72rem;letter-spacing:.05em">TRANSACTIONS</span>
            <select class="form-select form-select-sm ledger-month" style="width:auto;min-width:11rem">
                ${options}
            </select>
        </div>`;

    if (!visible.length) {
        html += `<div class="border rounded text-center text-muted py-4">
                    No transactions in ${escLedger(_fmtMonth(selected))}.
                 </div>`;
        el.innerHTML = html;
        _wireLedgerSelect(el);
        return;
    }

    html += `
        <!-- Only this region scrolls, so the summary above and the totals below stay put. -->
        <div class="ledger-scroll border rounded" style="max-height:44vh;overflow-y:auto;overflow-x:auto">
        <table class="table table-sm align-middle mb-0" style="font-variant-numeric:tabular-nums">
            <thead>
                <tr>
                    <th class="ledger-th">Date</th>
                    <th class="ledger-th">Description</th>
                    <th class="ledger-th text-end">Charge</th>
                    <th class="ledger-th text-end">Payment</th>
                    <th class="ledger-th text-end">Balance</th>
                </tr>
            </thead>
            <tbody>`;

    if (!showAll && firstIdx > 0) {
        html += `<tr class="text-muted" style="background:#fafbfd">
            <td class="small">—</td>
            <td class="small fst-italic">Balance brought forward</td>
            <td class="text-end small">—</td>
            <td class="text-end small">—</td>
            <td class="text-end text-nowrap small fw-semibold">${_ledgerBal(opening)}</td>
        </tr>`;
    }

    html += visible.map(r => {
        const isCharge = r.kind === 'charge';
        const desc = isCharge
            ? `${escLedger(r.machine || 'Cycle')} · ${Math.round(r.minutes || 0)} min` +
              (r.kwh > 0.0001 ? ` · ${r.kwh.toFixed(3)} kWh` : '')
            : `Payment received${r.month ? ' · for ' + escLedger(r.month) : ''}` +
              (r.notes ? ` <span class="text-muted">(${escLedger(r.notes)})</span>` : '');

        return `<tr${isCharge ? '' : ' style="background:rgba(27,94,32,.04)"'}>
            <td class="text-nowrap text-muted small">${_fmtDate(r.date)}</td>
            <td class="small">${desc}</td>
            <td class="text-end small">${isCharge ? _eur(r.charge) : '<span class="text-muted">—</span>'}</td>
            <td class="text-end small text-success">${isCharge ? '<span class="text-muted">—</span>' : _eur(r.payment)}</td>
            <td class="text-end text-nowrap small">${_ledgerBal(r.balance)}</td>
        </tr>`;
    }).join('');

    const closingLabel = showAll ? 'Closing balance' : `Closing balance — ${_fmtMonth(selected)}`;
    const closeColor   = closing > 0.001 ? '#c62828' : closing < -0.001 ? '#1b5e20' : '#6c757d';

    html += `</tbody></table></div>
        <table class="table table-sm mb-0 mt-1" style="font-variant-numeric:tabular-nums">
            <tbody>
                <tr class="fw-bold">
                    <td>${escLedger(closingLabel)}</td>
                    <td class="text-end" style="width:5.5rem">${_eur(periodCharged)}</td>
                    <td class="text-end" style="width:5.5rem">${_eur(periodPaid)}</td>
                    <td class="text-end text-nowrap" style="width:7rem;color:${closeColor}">
                        ${closing < -0.001 ? _eur(Math.abs(closing)) + ' cr' : _eur(closing)}
                    </td>
                </tr>
            </tbody>
        </table>`;

    el.innerHTML = html;
    _wireLedgerSelect(el);
}

function _ledgerBal(b) {
    if (b >  0.001) return `<span class="text-danger fw-semibold">${_eur(b)}</span>`;
    if (b < -0.001) return `<span class="text-success fw-semibold">${_eur(Math.abs(b))} cr</span>`;
    return '<span class="text-muted">€0.00</span>';
}

function _wireLedgerSelect(el) {
    const sel = el.querySelector('.ledger-month');
    if (!sel) return;
    sel.addEventListener('change', () => {
        el.dataset.ledgerMonth = sel.value;
        _paintLedger(el, sel.value);
    });
}
