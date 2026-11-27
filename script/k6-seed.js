// Наповнення БД тестовими компаніями через API (щоб GetAll був «важким»).
// Запуск (Windows cmd, з кореня репозиторію):
//   docker run --rm -i --network hlse-asv_backend -e COUNT=3000 grafana/k6 run - < script\k6-seed.js
import http from 'k6/http';
import { check } from 'k6';

const BASE = __ENV.BASE_URL || 'http://nginx';
const RUN = __ENV.LAB6_SEED_RUN || Date.now().toString(36); // унікальні email при повторних запусках

export const options = {
  thresholds: { checks: ['rate==1'] },
  scenarios: {
    seed: {
      executor: 'shared-iterations',
      vus: 20,
      iterations: Number(__ENV.COUNT || 3000),
      maxDuration: '10m',
    },
  },
};

export default function () {
  const n = `${RUN}-${__VU}-${__ITER}`;
  const body = JSON.stringify({
    name: `Seed Company ${n}`,
    email: `seed-${n}@example.com`,
    address: `${__ITER} Test Street, Kyiv`,
  });
  const res = http.post(`${BASE}/api/Companies/Create`, body, {
    headers: { 'Content-Type': 'application/json' },
  });
  check(res, { 'created (200)': (r) => r.status === 200 });
}
