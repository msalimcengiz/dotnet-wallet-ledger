// Transfers between random pairs of ACCOUNTS accounts, VUS clients back to back.
// Few accounts = every request fights over the same rows; many accounts = almost no contention.
import http from 'k6/http';
import { check } from 'k6';
import { Counter, Rate } from 'k6/metrics';

const TARGET = __ENV.TARGET || 'http://gateway:8080';
const STRATEGY = __ENV.STRATEGY || 'Pessimistic';
const ACCOUNTS = parseInt(__ENV.ACCOUNTS || '1000', 10);
const NAME = __ENV.NAME || 'run';

export const options = {
  vus: parseInt(__ENV.VUS || '32', 10),
  duration: __ENV.DURATION || '30s',
  setupTimeout: '300s',
  summaryTrendStats: ['med', 'p(95)', 'p(99)', 'max'],
};

const retries = new Counter('transfer_retries');   // attempts beyond the first, as reported by X-Attempts
const busy = new Rate('transfer_busy');            // 503: retry budget exhausted

const json = (token, extra = {}) => ({ headers: Object.assign({ 'Content-Type': 'application/json', Authorization: `Bearer ${token}` }, extra) });
const uuid = () => 'xxxxxxxx-xxxx-4xxx-8xxx-xxxxxxxxxxxx'.replace(/x/g, () => Math.floor(Math.random() * 16).toString(16));

function login(email, password) {
  const res = http.post(`${TARGET}/auth/login`, JSON.stringify({ email, password }), { headers: { 'Content-Type': 'application/json' } });
  if (res.status !== 200) throw new Error(`login failed: ${res.status} ${res.body}`);
  return res.json('accessToken');
}

export function setup() {
  const teller = login('teller@ledger.local', __ENV.TELLER_PASSWORD || 'Teller-demo-only-1');
  const email = `bench-${uuid()}@ledger.local`;
  const password = `Bench-${uuid()}`;
  http.post(`${TARGET}/auth/register`, JSON.stringify({ email, password }), { headers: { 'Content-Type': 'application/json' } });
  const token = login(email, password);

  const accounts = [];
  for (let i = 0; i < ACCOUNTS; i += 50) {
    const n = Math.min(50, ACCOUNTS - i);
    const opened = http.batch(Array.from({ length: n }, () =>
      ['POST', `${TARGET}/accounts`, JSON.stringify({ name: 'bench', currency: 'TRY' }), json(token)]));
    opened.forEach((r) => accounts.push(r.json('id')));
    // Deposits all debit the one treasury row, so send them one after another.
    accounts.slice(i).forEach((id) => {
      const r = http.post(`${TARGET}/deposits`, JSON.stringify({ accountId: id, amount: 1000000000 }),
        json(teller, { 'Idempotency-Key': uuid(), 'X-Ledger-Strategy': 'StoredProcedure' }));
      if (r.status !== 201) throw new Error(`deposit failed: ${r.status} ${r.body}`);
    });
  }
  return { token, accounts };
}

export default function ({ token, accounts }) {
  const from = Math.floor(Math.random() * accounts.length);
  const to = (from + 1 + Math.floor(Math.random() * (accounts.length - 1))) % accounts.length;
  const res = http.post(`${TARGET}/transfers`,
    JSON.stringify({ fromAccountId: accounts[from], toAccountId: accounts[to], amount: 1 + Math.floor(Math.random() * 100) }),
    json(token, { 'Idempotency-Key': uuid(), 'X-Ledger-Strategy': STRATEGY }));

  check(res, { created: (r) => r.status === 201 });
  busy.add(res.status === 503);
  const attempts = parseInt(res.headers['X-Attempts'] || '1', 10);
  if (attempts > 1) retries.add(attempts - 1);
}

export function handleSummary(data) {
  return { [`/results/${NAME}.json`]: JSON.stringify(data) };
}
