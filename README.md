# GWS Business Suite

GWS Business Suite is one self-hosted application that runs a small business end to end: its
public website and publishing, its customers and money, its knowledge base, its intelligence and
monitoring, and the platform it all runs on. It is a Blazor Server web app with native Mac and
Windows apps, an installable phone and tablet app (PWA), and a self-hosted AI assistant,
SentinelGPT.

The server runs in Docker. AI runs on self-hosted [Ollama](https://ollama.com) models, not a hosted
external AI API. The production setup sends a person's requests to the owner's Mac first and
background work to a separate AI server first, each falling back to the other. Many intelligence
feeds use public data. Some providers require their own API keys.

## Screenshots

![Overwatch: a 3D globe with live cameras and worldwide weather radar](.github/screenshots/overwatch.jpg)

| | |
| --- | --- |
| ![World News: one story's coverage across outlets and languages](.github/screenshots/world-news.jpg) | ![Sentinel: a private, Notion-style workspace](.github/screenshots/sentinel.jpg) |
| **World News** groups each story's coverage across outlets and languages. | **Sentinel**, each person's private workspace of pages, databases and boards. |
| ![Home: what needs attention across the business](.github/screenshots/home.jpg) | ![Logs: warnings and errors grouped by cause](.github/screenshots/logs.jpg) |
| **Home** shows what needs attention across the business. | **Logs** groups errors from the server, browsers and the Mac app by cause. |
| ![Dev Tools: the number and binary converter](.github/screenshots/dev-tools.jpg) | |
| **Dev Tools** includes a number, binary and text converter. | |

*Captured from a development copy on 12-11-26.*

## What it does

The admin side is organised into workspaces, each a rail icon with its own pages.

| Workspace | What's in it |
| --- | --- |
| **Home** | A dashboard of what needs attention, Mail (Gmail API or IMAP, with Gmail-style bulk actions and shortcuts), Community and shared boards, My day, Loose ends, SentinelGPT's operator, commands, commitments and activity, AI health, and **Project Rewire**, a private personal-development module (check-ins, journal, goals, loops and reviews). |
| **Work** | **Sentinel**, a Notion-style workspace that edits like Notion (block handles and drag with a drop line, right-click block menus with Turn into, Notion's keyboard shortcuts): pages, databases with views, Kanban boards and sprints, whiteboards, templates, comments, version history, page locks with Touch ID or a PIN, daily notes, a web clipper, email-in and Notion import. Each person's Sentinel is private until they share it. Also Mind Maps. |
| **Intelligence** | **Overwatch**, a 3D globe (CesiumJS on the web, MapKit in the Mac app) with live traffic cameras worldwide and layers for weather radar, alerts, traffic, aircraft, ships, satellites, conflict, hazards, fires, outages, travel advice and air quality. Also **World News** (stories clustered across about 80 outlets and languages), Media Watch and Civic Watch (government and local events). **Threat Intelligence** investigates IPs, domains, URLs, file hashes and CVEs against free public sources, keeps cases with evidence and reports, watches your own domains, servers and software, and follows new signals. Its People search covers people in public roles only (sanctions lists, wanted notices, Wikidata, SEC and lobbying filings, offshore-leaks records), with a purpose recorded for every search, list screening with a review queue, adverse news, profiles with a connection graph, and a due-diligence report; Overwatch can shade countries by these counts. It never covers home addresses, phone numbers, face matching, live location or anyone under 18. |
| **Publishing** | **Posts**, which opens on **AI Studio**: research trends, generate a full article with SentinelGPT, fact-check it (Roslyn-compiled code samples, claims against official docs, links and SEO) and publish it. Also the post editor for review and hand edits, a block-based page editor with draft/live publishing, a content calendar, SEO audit, localisation, comments, the media library, site design, menus and themes, automatic social cards for every page and post, form submissions, podcasts and Live Show (WebRTC broadcasting with a TURN relay). Growth Studio analytics and reports, affiliate links and rotations, and CJ Ads commissions live here too. |
| **Business** | CRM with deal scoring and client impact, billing and invoices, time tracking, cash flow, support tickets with SLAs, scheduling and bookings, email campaigns, Business Intelligence dashboards and a client portal. |
| **Platform** | Workflow automation (a node-based builder with schedules and OAuth connections), Docker container management, **Logs** (errors from the server, browsers and the apps, grouped by cause, with traces), Dev Tools (encoders, formatters, generators and a number and binary converter), a tamper-evident security audit trail, privacy operations (requests, retention and erasure) and user management. |

**SentinelGPT** is available on every admin page. It answers questions with citations from the
app's own data, and with your approval it acts through tools: pages, databases, boards, CRM and
automations. It uses the deployment's configured Ollama routing, and its work is private to the
person who asked.

**The public site** (pages, articles, portfolio, forms and newsletters) is served by the same
app from the CMS.

## Clients

- **Web:** any modern browser. Admin pages adapt from phone to desktop.
- **Mac app** (`src/GwsBusinessSuite.App`, .NET MAUI on Mac Catalyst): the admin pages in a
  native window with a toolbar and menus, a native MapKit Overwatch, local Ollama models,
  on-device dictation and text recognition, and offline reading. **Open Apps** launches
  the installed Sentinel, Kanban, Overwatch, World News and Threat Intelligence apps. Each
  opens its own tools full-window without the rail, keeps its own sign-in, and opens a link
  to another app's pages in that app.
- **Windows app** (the same MAUI project on Windows): the admin pages in a native window, with
  Start menu and desktop shortcuts that open Sentinel and Kanban as their own apps.
- **Sentinel menu bar** (`src/GwsBusinessSuite.SentinelMenuBar`): a Mac menu-bar companion for
  quick notes and board cards.
- **Phones and tablets:** install the site as an app (PWA) for push notifications.
- **SentinelCLI** (`src/SentinelCLI`): a terminal coding agent on local Ollama models.

Staff sign in with their GWS username and password on the web, the installed web app, the
Windows app and each of the six Mac apps. The owner can also sign in with Touch ID or Face ID.

## Install the desktop apps

### Mac

The downloadable installer is an Apple silicon package for macOS 14 or later. Once a
Mac release is published, download `GWS-Business-Suite-macOS-arm64.pkg` from
[GitHub Releases](https://github.com/granticusmaximus/GwsBusinessSuite/releases), quit any
open GWS apps, then open the package in Installer. It puts the main app and the five
independent workspace apps (Sentinel, Kanban, Overwatch, World News and Threat Intelligence) in
Applications. The apps connect to the hosted GWS service.
The installer does not need a source checkout, .NET, or Xcode on the receiving Mac.

In the Mac app, choose **Settings… → Check GitHub for Updates…**. If a newer installer is
available, the app offers to open its release page. The download and install are manual.

For a local build, run `./scripts/install-gws-mac.sh` from the checkout. That install also
includes the Sentinel menu-bar companion. Use **Settings… → Update from Local Checkout…**
in the main app to run the local updater. Maintainers build the downloadable package with
`./scripts/package-gws-mac-release.sh`.

### Windows

Download `GWS-Business-Suite-Setup-x64.exe` (or the portable
`GWS-Business-Suite-windows-x64.zip`) from
[GitHub Releases](https://github.com/granticusmaximus/GwsBusinessSuite/releases) and run it. It
installs GWS Business Suite with GWS Sentinel and GWS Kanban shortcuts, and connects to the
hosted GWS service. Both platforms' installers are built by `.github/workflows/desktop-release.yml`.

## Repository structure

| Project | Purpose |
| --- | --- |
| `src/GwsBusinessSuite.Domain` | Entities, value objects and business rules (no dependencies) |
| `src/GwsBusinessSuite.Application` | Use cases, service contracts, DTOs and validation |
| `src/GwsBusinessSuite.Infrastructure` | EF Core (SQLite), HTTP clients and external integrations |
| `src/GwsBusinessSuite.Web` | The Blazor Server app, API endpoints and public site |
| `src/GwsBusinessSuite.OllamaKit` | Shared Ollama client and model handling |
| `src/GwsBusinessSuite.SentinelAgentKit` | SentinelGPT's agent tools and prompts |
| `src/GwsBusinessSuite.WorldNewsKit` | World News clustering, analysis and coverage rules |
| `src/GwsBusinessSuite.App` | The Mac app (MAUI) |
| `src/GwsBusinessSuite.SentinelMenuBar` | The Mac menu-bar companion |
| `src/SentinelCLI` | The terminal coding agent |
| `tests/GwsBusinessSuite.Tests` | Unit, service and Playwright browser tests |

The code follows Clean Architecture, with dependencies pointing inward only:
`Web -> Application`, `Infrastructure -> Application + Domain`, `Application -> Domain`.
Components stay thin, and business logic lives in Application services.

## Getting started

Prerequisites: the .NET 10 SDK. The Mac app also needs the .NET MAUI workload and Xcode.

```bash
dotnet run --project src/GwsBusinessSuite.Web/GwsBusinessSuite.Web.csproj
```

The app creates its SQLite database and applies migrations on first start. Optional settings
(mail, push, cameras with keys, TURN) are listed in `.env.example`; everything else works
without configuration.

## Checking a change

```bash
./scripts/verify-release.sh --fast --filter <tests-for-the-changed-area>
```

`--fast` runs every static and build check (breakpoint lint, patch whitespace, Docker Compose
rendering, restore, vulnerability audit, Release build, and on a Mac a Release build of the Mac
app when your branch touches it), the repo-wide guard tests and the tests you name, in a minute
or two. CI runs the full suite of more than 6,000 tests, including Playwright browser tests, so
run `./scripts/verify-release.sh` without `--fast` locally only for broad changes. A result of
`PARTIAL` locally only means the deployed-site checks (and, under `--fast`, the full suite)
were not run. Warnings fail the build.

The native clients build separately, so server work never needs the MAUI workloads:

```bash
dotnet build src/GwsBusinessSuite.App/GwsBusinessSuite.App.csproj -f net10.0-maccatalyst
```

## Deployment

All work goes to the `dev` branch. Each push to `dev` runs `.github/workflows/ci.yml`: it opens
(or reuses) a `dev` -> `main` pull request, runs the full release gate once, and when it passes
merges the pull request with a merge commit, moves `dev` up to it and starts
`.github/workflows/deploy.yml`. Mark the pull request as a draft, or put `[wip]` or `[no-deploy]`
in the commit message, to hold it.

`deploy.yml` doesn't test again. It builds the Docker image (tagged with the commit) on the
server, restarts the containers, checks readiness with automatic rollback, and checks the live
site. Data, logs and backups live on a persistent Docker volume.

Because CI moves `dev` after each merge, run `git pull --rebase` before pushing again.

For Live Show viewers on restrictive networks, an optional coturn relay is included:

1. Point a DNS-only record (for example `turn.example.com`) at the host.
2. Copy the TURN settings from `.env.example` into the host's `.env` with a long random secret.
3. Allow TCP/UDP 3478 and UDP 49160-49200 in the firewall.
4. Deploy. The workflow adds `docker-compose.turn.yml` when the TURN variables are set.

## Database migrations

The DbContext lives in Infrastructure and the startup project is Web. These wrappers pass
both projects for you:

```bash
./scripts/add-migration.sh <MigrationName>
./scripts/remove-migration.sh
./scripts/update-database.sh   # optional: the app migrates on startup
```

Review generated files under `src/GwsBusinessSuite.Infrastructure/Migrations/` before committing.

## Contributing

Work on `dev`. A green CI run there merges into `main`, and every change to `main` deploys to
production, so run `./scripts/verify-release.sh --fast` with your tests and get a passing
result before pushing. The working rules (shipping, conventions, known traps and the
production environment) and the user guides are kept outside the public repository.
