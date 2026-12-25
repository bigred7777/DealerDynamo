# DealerPlatform.Web

The staff console: a React and TypeScript single-page app built with Vite. The API serves the production build from
`src/DealerPlatform.Api/wwwroot` (git-ignored) under a strict Content-Security-Policy, so the app has no inline script or style and loads
nothing from other origins.

You need Node.js 22 or later. From this folder:

```sh
npm install
```

## Run it

The usual way is the AppHost, started with `aspire run` from the repository root (see the root README): it runs `npm install`, then
`npm run dev` as the `web` resource once the API is running, and passes the API's address in `API_HTTPS`.

Without Aspire, start the API yourself and point the dev server at it:

```sh
DP_API_ORIGIN=https://localhost:52133 npm run dev
```

(`$env:DP_API_ORIGIN="https://localhost:52133"; npm run dev` in PowerShell.) The first of these that is set wins: `API_HTTPS`, then
`services__api__https__0` (both set by the AppHost), then `DP_API_ORIGIN`, then `https://localhost:52133` (the API's launch profile). The
proxy skips certificate checks only when that origin's host is `localhost`, `127.0.0.1` or `::1` (the API's development certificate) and
verifies the certificate of any other host.

The dev server is HTTPS only: the API's `__Host-` cookies are accepted only over HTTPS. It makes its own self-signed certificate on first start
(kept under `node_modules/.vite`), so the browser shows a warning the first time. Requests whose first path segment is one the server owns
(`/api`, `/ops`, `/openapi`, `/intake`, `/webhooks`, `/u`, `/health`, `/hubs`) are proxied to the API; every other path is the app. App routes
never have a dot in their last path segment, because the server treats such paths as files.

## Scripts

| Script | What it does |
| --- | --- |
| `npm run dev` | Vite dev server (HTTPS) |
| `npm run build` | Type-checks (`tsc -b`), then builds into `../DealerPlatform.Api/wwwroot`, emptying it first |
| `npm run preview` | Serves the last build locally |
| `npm run lint` | ESLint (TypeScript, React hooks, `jsx-a11y` strict); any warning fails |
| `npm run typecheck` | `tsc -b`: type-checks the browser code (`tsconfig.app.json`) and the Node tooling (`tsconfig.node.json`); emits nothing |
| `npm test` / `npm run test:watch` | Vitest (jsdom, Testing Library, `vitest-axe`), once or watching |
| `npm run e2e` | Playwright end-to-end smoke tests in `e2e/` (Chromium) against the stack `aspire run` started; see the root README, "The staff console", for the environment variables (install the browser first: `npx playwright install chromium`) |
| `npm run e2e:build` | The production build served by the API: loads under its Content-Security-Policy with no console error (`npm run build` first) |
| `npm run gen:api` | Generates `src/api/schema.d.ts` from `openapi/v1.json` |
| `npm run check:api` | Fails if `src/api/schema.d.ts` is out of date with `openapi/v1.json` |

`src/DealerPlatform.Api/wwwroot` is only this app's build output: git-ignored, emptied and rewritten by every `npm run build`, and served by the
API. Building the web app before running the server tests is safe: their test host uses its own temporary web root and ignores that folder.

For a deployment, run `npm run build` before `dotnet publish src/DealerPlatform.Api`: the build then ships in the publish output's `wwwroot`.
Restart the API after replacing that folder, since the API takes its web root when it starts (one started without a build serves none until it
is restarted).

## Regenerating API types

`openapi/v1.json` is a snapshot of the API's OpenAPI document. A server test compares it with the live document, so never edit or reformat it
by hand (lint ignores it, and so does `src/api/schema.d.ts`). When the API changes, write the document again from the repository root, then
regenerate the types from this folder:

```sh
# The target writes nothing when the API project is already built and unchanged, so touch one of its source files first.
# It fails when src/DealerPlatform.Api/wwwroot does not exist: create it empty.
touch src/DealerPlatform.Api/Program.cs
dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument -p:OpenApiDocumentsDirectory=/tmp/dp-openapi
cp /tmp/dp-openapi/DealerPlatform.Api.json src/DealerPlatform.Web/openapi/v1.json
```

In PowerShell:

```powershell
(Get-Item src/DealerPlatform.Api/Program.cs).LastWriteTime = Get-Date
dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument -p:OpenApiDocumentsDirectory=$env:TEMP/dp-openapi
Copy-Item $env:TEMP/dp-openapi/DealerPlatform.Api.json src/DealerPlatform.Web/openapi/v1.json
```

On a checkout where the web app has never been built, `src/DealerPlatform.Api/wwwroot` does not exist and the target fails while starting the
API (`System.IO.DirectoryNotFoundException: .../src/DealerPlatform.Api/wwwroot/`, from the static web assets loader): create the folder first
(`mkdir src/DealerPlatform.Api/wwwroot`; an empty folder is enough), or run `npm run build` once.

Copy the file as it is (no added trailing newline). Then, from this folder:

```sh
npm run gen:api
npm run check:api
```

Commit `openapi/v1.json` and `src/api/schema.d.ts` together.
