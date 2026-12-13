import http from 'k6/http';
import { check, sleep } from 'k6';
import exec from 'k6/execution';
import { Trend, Rate, Counter } from 'k6/metrics';

const base = 'http://host.docker.internal:5000';
const latency = new Trend('feed_ms', true);
const errors = new Rate('feed_errors');
const requests = new Counter('feed_requests');
export const options = {
  setupTimeout: '180s',
  scenarios: {
    warmup: { executor: 'constant-vus', vus: 10, duration: '10s', gracefulStop: '5s' },
    measured: { executor: 'constant-vus', vus: 10, duration: '60s', startTime: '15s', gracefulStop: '5s' },
  },
  summaryTrendStats: ['med', 'p(95)', 'p(99)', 'max'],
  thresholds: { feed_errors: ['rate<0.01'], checks: ['rate==1'] },
};

export function setup() {
  const tokens = [];
  for (let i = 1; i <= 5; i++) {
    const response = http.post(`${base}/api/auth/login`, JSON.stringify({
      EmailOrUsername: `user_${String(i).padStart(5, '0')}@seed.local`,
      Password: __ENV.SEED_PASSWORD,
    }), { headers: { 'Content-Type': 'application/json', 'Idempotency-Key': `c31-${Date.now()}-${i}` }, timeout: '10s' });
    if (response.status !== 200) throw new Error(`Seed login ${i}: HTTP ${response.status}`);
    const token = response.json('accessToken') || response.json('token');
    if (!token) throw new Error(`Seed login ${i}: missing token`);
    tokens.push(token);
    const headers = { Authorization: `Bearer ${token}` };
    const profile = http.get(`${base}/api/taste/profile`, { headers, timeout: '15s' });
    if (profile.status !== 200) throw new Error(`Profile ${i}: HTTP ${profile.status}`);
    if (!profile.json('clusters').length) {
      const grid = http.get(`${base}/api/taste/onboarding-grid`, { headers, timeout: '30s' });
      if (grid.status !== 200) throw new Error(`Grid ${i}: HTTP ${grid.status}`);
      const postIds = grid.json().slice(0, 6).map(image => image.postId);
      if (postIds.length !== 6) throw new Error('Onboarding grid has fewer than six images');
      const onboard = http.post(`${base}/api/taste/onboarding`, JSON.stringify({ postIds }), {
        headers: { ...headers, 'Content-Type': 'application/json', 'Idempotency-Key': `c31-onboard-${Date.now()}-${i}` }, timeout: '30s',
      });
      if (onboard.status !== 200 || !onboard.json('clusters').length)
        throw new Error(`Onboarding ${i}: HTTP ${onboard.status}`);
    }
  }
  return tokens;
}

export default function (tokens) {
  // Ten VUs share five onboarded identities; no login in VU iterations.
  const token = tokens[(exec.vu.idInTest - 1) % tokens.length];
  const response = http.get(`${base}/api/posts/feed?page=1&pageSize=20`, {
    headers: { Authorization: `Bearer ${token}` }, timeout: '10s',
  });
  let valid = false;
  try { valid = response.status === 200 && Array.isArray(response.json('data')); } catch (_) { /* invalid JSON fails the check */ }
  check(response, { 'feed 200 with data array': () => valid });
  if (exec.scenario.name === 'measured') {
    latency.add(response.timings.duration);
    errors.add(!valid);
    requests.add(1);
  }
  // <= 5 req/s across ten VUs, below gateway's 600 req/min/IP.
  sleep(2);
}
