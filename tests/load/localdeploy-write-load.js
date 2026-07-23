import http from 'k6/http';
import { check, sleep } from 'k6';

const baseUrl = (__ENV.BASE_URL || 'http://host.docker.internal').replace(/\/$/, '');

export const options = {
  vus: 2,
  duration: '1m',
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(95)<500'],
  },
};

export default function () {
  const title = `k6 write task ${__VU}-${__ITER}`;
  const create = http.post(`${baseUrl}/api/tasks`, JSON.stringify({ title }), {
    headers: { 'Content-Type': 'application/json' },
  });

  check(create, {
    'create returned 201': (res) => res.status === 201,
  });

  if (create.status !== 201) {
    return;
  }

  const task = create.json();
  sleep(0.2);

  const update = http.put(`${baseUrl}/api/tasks/${task.id}`, JSON.stringify({ status: 'Completed' }), {
    headers: { 'Content-Type': 'application/json' },
  });

  check(update, {
    'update returned 200': (res) => res.status === 200,
  });
  sleep(0.2);

  const remove = http.del(`${baseUrl}/api/tasks/${task.id}`);

  check(remove, {
    'delete returned 204': (res) => res.status === 204,
  });
  sleep(0.2);
}
