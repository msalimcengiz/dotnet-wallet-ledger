// Transfers with an Idempotency-Key, retried with the same key until the API gives a final
// answer, so a crash between "committed" and "responded" can never move money twice.
// Logs one line per request (ACK / REJECT / GAVEUP); the chaos script checks every one of them.
import http from 'k6/http';
import { sleep } from 'k6';

const TARGET = __ENV.TARGET || 'http://gateway:8080';
const ACCOUNTS = 40;
const STRATEGIES = ['Optimistic', 'Pessimistic', 'StoredProcedure'];

export const options = {
  vus: parseInt(__ENV.VUS || '20', 10),
  duration: __ENV.DURATION || '90s',
  gracefulStop: '60s',
  setupTimeout: '120s',
};

const json = (token, extra = {}) => ({ timeout: '5s', headers: Object.assign({ 'Content-Type': 'application/json', Authorization: `Bearer ${token}` }, extra) });
const uuid = () => 'xxxxxxxx-xxxx-4xxx-8xxx-xxxxxxxxxxxx'.replace(/x/g, () => Math.floor(Math.random() * 16).toString(16));

function login(email, password) {
  const res = http.post(`${TARGET}/auth/login`, JSON.stringify({ email, password }), { headers: { 'Content-Type': 'application/json' } });
  if (res.status !== 200) throw new Error(`login failed: ${res.status} ${res.body}`);
  return res.json('accessToken');
}

export function setup() {
  const teller = login('teller@ledger.local', __ENV.TELLER_PASSWORD || 'Teller-demo-only-1');
  const email = `chaos-${uuid()}@ledger.local`;
  const password = `Chaos-${uuid()}`;
  http.post(`${TARGET}/auth/register`, JSON.stringify({ email, password }), { headers: { 'Content-Type': 'application/json' } });
  const token = login(email, password);
  const accounts = [];
  for (let i = 0; i < ACCOUNTS; i++) {
    const id = http.post(`${TARGET}/accounts`, JSON.stringify({ name: 'chaos', currency: 'TRY' }), json(token)).json('id');
    // Small enough that accounts run dry during the run and some transfers must be refused.
    const r = http.post(`${TARGET}/deposits`, JSON.stringify({ accountId: id, amount: 2000 }), json(teller, { 'Idempotency-Key': uuid() }));
    if (r.status !== 201) throw new Error(`deposit failed: ${r.status} ${r.body}`);
    accounts.push(id);
  }
  console.log(`READY ${accounts.length}`);
  return { token, accounts };
}

export default function ({ token, accounts }) {
  const key = uuid();
  const from = Math.floor(Math.random() * accounts.length);
  const to = (from + 1 + Math.floor(Math.random() * (accounts.length - 1))) % accounts.length;
  const body = JSON.stringify({ fromAccountId: accounts[from], toAccountId: accounts[to], amount: 1 + Math.floor(Math.random() * 600) });
  const params = json(token, { 'Idempotency-Key': key, 'X-Ledger-Strategy': STRATEGIES[Math.floor(Math.random() * 3)] });

  const deadline = Date.now() + 50000;
  for (let attempt = 0; Date.now() < deadline; attempt++) {
    const res = http.post(`${TARGET}/transfers`, body, params);
    if (res.status === 201 || res.status === 200) return console.log(`ACK ${key} ${res.json('id')}`);
    if (res.status === 422) return console.log(`REJECT ${key}`);
    if (res.status >= 400 && res.status < 500) return console.log(`UNEXPECTED ${key} ${res.status}`);
    sleep(Math.min(0.1 * 2 ** attempt, 2)); // connection refused, 502 from the gateway, 503 from the API
  }
  console.log(`GAVEUP ${key}`);
}
