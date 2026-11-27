// Навантажувальний тест через k6. Запуск (Windows cmd, з кореня репозиторію):
//   docker run --rm -i --network hlse-asv_backend -e VUS=50 -e DURATION=30s grafana/k6 run - < script\k6-load.js
// Змінні: VUS, DURATION, BASE_URL (за замовч. http://nginx), TARGET_PATH (за замовч. /api/Companies/GetAll)
import http from 'k6/http';
import { check } from 'k6';
import { Counter, Rate } from 'k6/metrics';
import exec from 'k6/execution';

const hits = new Counter('hits');
const BASE = __ENV.BASE_URL || 'http://nginx';
const TARGET = __ENV.TARGET_PATH || '/api/Companies/GetAll';
const RATE = Number(__ENV.LAB6_RATE || 0);
const SOURCE = __ENV.LAB6_SOURCE;
const successful = new Counter('successful_requests');
const wrongSource = new Rate('wrong_db_source');

export const options = RATE ? {
  scenarios: {
    mixed: {
      executor: 'constant-arrival-rate',
      rate: RATE,
      timeUnit: '1s',
      duration: __ENV.DURATION || '20s',
      preAllocatedVUs: Number(__ENV.LAB6_VUS || 100),
      maxVUs: Number(__ENV.LAB6_VUS || 100),
      gracefulStop: '10s',
    },
  },
  summaryTrendStats: ['p(95)', 'p(99)'],
} : {
  vus: Number(__ENV.VUS || 50),
  duration: __ENV.DURATION || '30s',
  summaryTrendStats: ['avg', 'med', 'p(90)', 'p(95)', 'p(99)', 'max'],
  thresholds: {
    // Порожні пороги змушують k6 показати розбивку лічильника по інстансах
    'hits{instance:company-1}': ['count>=0'],
    'hits{instance:company-2}': ['count>=0'],
    'hits{instance:company-3}': ['count>=0'],
    'hits{instance:unknown}': ['count>=0'],
    'http_req_failed': ['rate<1'],
  },
};

export function setup() {
  if (!RATE) return;

  const res = http.get(`${BASE}${TARGET}`, { timeout: '6s' });
  if (res.status !== 200 || res.headers['X-Db-Source'] !== SOURCE) {
    throw new Error(`Expected a 200 catalog response from ${SOURCE}, got ${res.status} from ${res.headers['X-Db-Source']}`);
  }
  const seedPrefix = `seed-${__ENV.LAB6_SEED_RUN}-`;
  const companies = res.json()
    .filter((company) => company.email.startsWith(seedPrefix))
    .sort((a, b) => a.id.localeCompare(b.id))
    .slice(0, 128);
  if (!companies.length) throw new Error('Seed companies before running the benchmark');
  return companies;
}

export default function (companies) {
  if (RATE) {
    const iteration = exec.scenario.iterationInTest;
    const isWrite = iteration % 10 === 0;
    const params = { timeout: '6s' };
    let res;
    let correctSource = true;
    if (isWrite) {
      const company = companies[(iteration / 10) % companies.length];
      const suffix = company.name.endsWith(' Lab6-A') ? ' Lab6-B' : ' Lab6-A';
      params.headers = { 'Content-Type': 'application/json' };
      res = http.put(`${BASE}/api/Companies/Update`, JSON.stringify({
        id: company.id,
        name: company.name.replace(/ Lab6-[AB]$/, '').slice(0, 90) + suffix,
        email: company.email,
        address: company.address,
      }), params);
    } else {
      res = http.get(`${BASE}${TARGET}`, params);
      correctSource = res.headers['X-Db-Source'] === SOURCE;
      wrongSource.add(res.status === 200 && !correctSource);
    }
    successful.add(res.status === 200 && correctSource ? 1 : 0);
    return;
  }

  const res = http.get(`${BASE}${TARGET}`);
  const id = res.headers['X-Instance-Id'] || res.headers['X-Instance-ID'] || 'unknown';
  hits.add(1, { instance: id });
  check(res, { 'status < 500': (r) => r.status > 0 && r.status < 500 });
}
