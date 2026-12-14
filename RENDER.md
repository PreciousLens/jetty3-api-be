# Jetty3 API on Render + MongoDB Atlas

## What runs where
- **API:** Render Web Service `jetty3-api` (Docker, this repo)
- **DB:** MongoDB Atlas database `Jetty3StartUp`
- **UI:** Azure Static Web Apps (`green-coast-…`) — still calls the API via `VITE_API_BASE_URL`

## Create the service
1. Push this backend repo to Azure DevOps / GitHub and connect it in [Render](https://dashboard.render.com).
2. Use Blueprint (`render.yaml`) or **New → Web Service → Docker**, root = repo root containing `Dockerfile`.
3. Live URL: `https://jetty3-api-be.onrender.com` (confirm in the Render dashboard if renamed).

## Required secret env vars (Dashboard → Environment)

| Key | Notes |
|-----|--------|
| `ConnectionStrings__Mongo` | Atlas URI, e.g. `mongodb+srv://USER:PASS@cluster0….mongodb.net/?retryWrites=true&w=majority` |
| `Cas__ClientSecret` | NLNG CAS application secret |
| `Auth__LocalSigningKey` | Random ≥32 characters (JWT signing) |

Optional: `MONGODB_URI` is accepted as an alias for the Mongo connection string. Database name defaults to `Jetty3StartUp` (`Mongo__Database`).

## Atlas network access
Allow Render egress IPs, or temporarily `0.0.0.0/0` on the free cluster so the container can connect.

## Frontend
Set SWA build variable `VITE_API_BASE_URL` to the Render HTTPS URL (see `frontend/azure-static-web-apps-green-coast-08c0ec603.yml`). Redeploy the UI after the API URL is known.

## Local run against Atlas
```bash
cd Jetty3.Api
export ConnectionStrings__Mongo='mongodb+srv://…'
export Cas__ClientSecret='…'   # or: dotnet user-secrets set Cas:ClientSecret '…'
ASPNETCORE_ENVIRONMENT=Development ASPNETCORE_URLS=http://127.0.0.1:5050 dotnet run
curl -s http://127.0.0.1:5050/api/config
curl -s http://127.0.0.1:5050/healthz
```

## Admins
`Access__Admin` / `Access:Admin` includes:
- `daniel.memuletiwon@nlng.com`
- `mieadonye.hart@nlng.com`

Boot sync promotes both to `isAdmin` in Mongo `users`.
