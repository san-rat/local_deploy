# LocalDeploy Frontend

React + Vite dashboard for LocalDeploy Lab. Always run it through Docker Compose
(`docker compose up --build` → http://localhost). Vite dev mode (`npm run dev`) only
half-works: the proxy expects a natively-run backend on :8080, Compose does not publish
DB/Redis ports for it, and `/api/activity` proxies to the wrong service. Tests: `npm test`;
lint: `npm run lint`.
