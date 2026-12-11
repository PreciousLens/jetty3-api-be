# Jetty3 API (backend)

.NET 10 API for T7 / Jetty 3 Start-Up. Data: **MongoDB Atlas**. Auth: **NLNG CAS** (+ optional partner login).

## Docker (recommended)

```bash
cp .env.example .env   # set ConnectionStrings__Mongo, Cas__ClientSecret, Auth__LocalSigningKey
docker compose up -d --build
curl http://localhost:8080/healthz
curl http://localhost:8080/api/config
```

Or without compose:

```bash
docker build -t jetty3-api .
docker run --env-file .env -p 8080:8080 --name jetty3-api jetty3-api
```

Atlas must allow the host’s egress IP (or `0.0.0.0/0` on a free cluster).

## Layout

| Path | Purpose |
|------|---------|
| `Jetty3.Api/` | ASP.NET Core app |
| `Dockerfile` | Multi-stage publish |
| `docker-compose.yml` | One-service host |
| `render.yaml` | Optional Render Blueprint |
| `.env.example` | Env template (secrets stay out of git) |

## Admins

Configured via `Access__Admin` / `Access:Admin` (comma-separated). Default includes `daniel.memuletiwon@nlng.com` and `mieadonye.hart@nlng.com`.
