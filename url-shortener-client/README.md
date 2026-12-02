# URL Shortener — Angular 22 Client

Angular 22 frontend for the URL Shortener microservice. Connects to the **API Gateway** and authenticates users via **Keycloak OIDC**.

## Architecture

```
Browser → Angular Dev Server (port 4200)
                │
                ├─ /api/* ──proxy──► Shortener.Gateway (port 5295)
                │                         ├─ POST /api/links      → Links API
                │                         ├─ GET  /api/links/{code}
                │                         ├─ DEL  /api/links/{code}
                │                         └─ GET  /api/analytics/{code}
                │
                └─ Auth ──────────► Keycloak (port 8080)
                                    realm: shortener
```

## Prerequisites

| Tool | Version |
|---|---|
| Node.js | ≥ 20 |
| Angular CLI | 22.x (`npm i -g @angular/cli`) |
| Keycloak | Running at `http://localhost:8080` |
| .NET Aspire stack | Running (gateway at port 5295) |

## Keycloak Setup

1. Create a realm named **`shortener`**
2. Create a client with:
   - **Client ID**: `url-shortener-client`
   - **Client protocol**: `openid-connect`
   - **Access type**: Public
   - **Valid redirect URIs**: `http://localhost:4200/*`
   - **Web origins**: `http://localhost:4200`

## Running

```bash
cd url-shortener-client
npm start          # opens http://localhost:4200 automatically
# or
npm run dev
```

The dev server proxy (`proxy.conf.json`) forwards all `/api/*` requests to the gateway at `http://localhost:5295`, so no CORS issues.

## Features

| Page | Route | Auth |
|---|---|---|
| Home | `/` | Public |
| Login | `/login` | Public |
| Create Link | `/create` | Required |
| My Links | `/links` | Required |
| Analytics | `/analytics/:code` | Required |

### Create Link (`/create`)
- Paste any URL → get a short URL back instantly
- Optional custom alias and expiry date
- One-click copy to clipboard
- Direct link to analytics after creation

### My Links (`/links`)
- Look up any of your links by short code
- View destination URL and expiry
- Delete with confirmation dialog
- Jump to analytics

### Analytics (`/analytics/:code`)
- Total click count
- Peak day stat
- Visual bar chart of daily clicks
- Daily breakdown table

## Project Structure

```
src/
├── app/
│   ├── components/
│   │   └── navbar/         # Top navigation bar
│   ├── guards/
│   │   └── auth.guard.ts   # Redirects unauthenticated users to /login
│   ├── pages/
│   │   ├── home/           # Landing page
│   │   ├── login/          # Login prompt
│   │   ├── create-link/    # URL shortening form
│   │   ├── my-links/       # Link lookup + delete
│   │   └── analytics/      # Click stats + chart
│   ├── services/
│   │   ├── auth.service.ts      # Keycloak OIDC wrapper
│   │   ├── link.service.ts      # POST/GET/DELETE /api/links
│   │   └── analytics.service.ts # GET /api/analytics
│   ├── app.ts              # Root standalone component
│   └── app.routes.ts       # Route definitions
├── environments/
│   ├── environment.ts           # Dev config
│   └── environment.production.ts
└── styles.scss             # Global dark-theme styles
```
