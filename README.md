# jobs-scanner

A job-vacancy scanner for the Ukrainian market. It polls four job sites several times a day, stores every
listing in PostgreSQL, recognises the same job posted on different sites (or in several cities) as **one
vacancy**, and has an LLM judge only the vacancies it has not seen before against each user's own rules.
People review the result in a small web UI; the owner also gets a text report four times a day.

It has run in production on a small VPS since November 2026 and is used every day for a real job search.

**Stack:** .NET 10 (console app + ASP.NET Core minimal API), PostgreSQL 17, Dapper + Npgsql, plain
HTML/JS UI, Docker Compose, Node.js for the LLM-judging script, xUnit and `node:test` for tests.

## In numbers

Production database on 2026-12-17, four weeks after the move to PostgreSQL:

| | |
|---|---|
| Sources | 4: DOU, Djinni, robota.ua, work.ua |
| Scans | 4 a day by cron, 102 runs so far |
| Listings stored | 6,931 |
| Unique vacancies | 6,071 |
| Listings matched to an existing vacancy | 860 (703 exact, 14 by title words, 143 fuzzy), so 391 vacancies are shown as one card instead of several |
| AI verdicts | 1,146 by the model, plus 105 reused from identical titles at no cost |

## How it works

```mermaid
flowchart LR
    subgraph Sources
        DOU["DOU<br/>RSS"]
        DJ["Djinni<br/>RSS"]
        RB["robota.ua<br/>GraphQL"]
        WU["work.ua<br/>HTML"]
    end
    DOU & DJ & RB & WU --> SCAN["Scan pipeline<br/>parse · salary · tags"]
    SCAN --> PG[("PostgreSQL<br/>postings → vacancies")]
    PG --> MATCH["Cross-site matching<br/>exact → words → trigram"]
    MATCH --> PG
    PG --> CACHE{"Title already<br/>judged?"}
    CACHE -- yes --> PG
    CACHE -- no --> JUDGE["LLM-as-judge<br/>no tools, per profile"]
    JUDGE -- "keep / drop / check<br/>+ priority + reason" --> PG
    PG --> UI["Web UI<br/>accounts · profiles · marks"]
    PG --> REPORT["Text report<br/>4× a day"]
```

1. **Scan.** Cron runs a scan four times a day. Each search profile says what to ask each site (keywords,
   categories, remote, region, experience). A source is an `IJobSource` (`Sources/`): official RSS for DOU
   and Djinni, the site's GraphQL endpoint for robota.ua, server-rendered HTML for work.ua. Transient HTTP
   failures are retried; identical requests from different profiles within 10 minutes are sent once.
2. **Store.** Every listing is upserted by URL into `postings` with a content hash, so a changed listing is
   flagged. Salary text is parsed into min / max / currency; regex tags and a "reservation" flag (the
   employer can grant a military-service deferment, a common filter in Ukraine) are extracted from the text.
3. **Match.** A new listing is attached to an existing vacancy when it is the same job (see below);
   otherwise it becomes a new vacancy.
4. **Judge.** Only vacancies without a verdict for the profile's current rules go to the LLM. A vacancy whose
   normalised title already got a firm verdict in the same profile takes it over without a model call.
5. **Review.** The UI shows one card per vacancy with a chip per site, the AI verdict and reason, salary and
   tags; people mark vacancies as applied, starred or hidden, and report duplicates or scams. The owner can
   merge or split cards by hand.

## Key design decisions

- **One vacancy, many listings.** `postings` (one URL on one site) and `vacancies` (one real job) are separate
  tables. Matching (`Db/PostingWriter.cs`, keys in `VacancyKeys.cs`) runs within 60 days in four steps:
  same normalised title + company (legal forms like ТОВ / LLC ignored) → same title words
  (Engineer = Developer = розробник, "(Remote)" dropped) → `pg_trgm` similarity ≥ 0.85 with the same
  company *and* the same seniority and numbers → for Djinni, whose RSS has no company: similarity ≥ 0.9,
  another site, published within 3 days and exactly one candidate. False merges are worse than missed
  ones, so every fuzzy step is guarded; the rest is fixed in the UI (`match_method = manual`).
- **AI only for what is new.** Verdicts are stored per vacancy and profile, so a vacancy is judged once, not
  on every scan and not once per site. Re-posts and the same title in another city reuse an earlier verdict
  (`title-cache`), which saved about 8 % of model calls so far.
- **Rules are versioned by hash.** A profile's `rules_version` is a hash of its rules text and its owner's
  "about me". Editing one profile re-judges only that profile's current vacancies; verdicts that arrive for
  an outdated version are rejected as stale.
- **Tool-less judging.** Vacancy texts and users' rules are untrusted input, so the model that reads them
  can do nothing but answer. `tools/judge.mjs` starts the Claude Code CLI with no tools, no MCP servers and no
  settings, in an empty temp folder, and **fails closed**: if the startup event reports any tool, MCP server or
  API key, the run is refused. The script (not the model) holds the SSH access; vacancy ids, profile and
  rules version come from our own data, never from the answer; reasons are stripped of links and markup.
  One call per profile and chunk, so one profile's text cannot influence another's verdicts.
  `tools/live-check.mjs` runs the real model on made-up vacancies, one of them a prompt injection.
- **Per-user AI limits.** Several people can have accounts and their own profiles. The owner decides who
  gets AI verdicts and how many per day; the pending queue gives the owner's profiles priority and counts
  each person's verdicts over the last 24 hours. Scans are limited too: at most 2 enabled profiles and 25
  requests per profile per scan, an on-demand search at most once per 10 minutes, and profiles of people who
  have not visited for 5 days are paused.
- **A failing source never empties a list.** `source_fetches` records the last successful fetch per profile
  and source; a listing is "active" if it was in that fetch, so a site that is down keeps its previous list.
- **Defensive by default.** Passwords are PBKDF2-SHA512 (210k iterations); sessions, reset and registration
  links are random tokens stored as SHA-256 hashes; login attempts are throttled per login, per address and
  per login + address, and a flood of made-up keys cannot reset a running counter. `X-Forwarded-For` is trusted
  only from the proxy's private address. Links from job sites are kept only if they are `http(s)`.
- **Plain SQL.** Dapper over Npgsql, schema in embedded SQL migrations (`Db/Migrations/`) applied on start,
  an advisory lock keeps the cron scan and the UI's on-demand searches apart.

## Data model

| Table | What |
|---|---|
| `postings` | one listing on one site (URL is the identity): raw fields, description, tags, content hash, match method |
| `vacancies` | one real job; one or more postings point to it |
| `posting_profiles` | which profile's search found a listing, first / last seen |
| `source_fetches` | the last successful fetch per profile and source |
| `vacancy_verdicts` | `keep` / `drop` / `check`, priority 1–3, reason, method (`ai` / `title-cache` / `manual`), rules version |
| `profiles` | search profiles: owner, site config, the simple form it was built from, rules for the AI |
| `users`, `user_sessions`, `reset_links` | accounts; only hashes of passwords and tokens are stored |
| `user_marks`, `vacancy_reports` | each person's applied / starred / hidden marks; complaints about vacancies |
| `scan_requests`, `scan_runs`, `app_state` | on-demand searches, the scan log with source errors, the report cursor |

## Running locally

You need Docker. The UI and the report are in Ukrainian. First put your own owner key into a git-ignored `.env`:

```bash
echo "UI_OWNER_KEY=$(openssl rand -hex 24)" > .env
```

```powershell
"UI_OWNER_KEY=$([guid]::NewGuid().ToString('N'))" | Out-File -Encoding ascii .env
```

Then start Postgres and the UI:

```bash
docker compose up -d --build
```

Open `http://localhost:5177/?key=<your UI_OWNER_KEY>` once (the key moves into an HttpOnly cookie; you can set a
login and password on `/profiles` afterwards). The UI is published on `127.0.0.1` only. On the first start the profiles in `profiles.json` and their rules in
`filter-rules.md` are copied into the database; after that they are edited in the UI.

The database starts empty. To fill it, run a scan (this asks the real job sites, so do not run it in a loop):

```bash
docker compose run --rm scan                 # all enabled profiles
docker compose run --rm scan --report        # the text report
```

Set `JOBS_UI_NO_SEARCH=1` to keep the UI itself from asking the sites (it searches right after a profile
changes). Without Docker for the app, start only the database and run the .NET project:

```powershell
docker compose up -d db
$env:JOBS_DB = "Host=localhost;Port=55433;Database=jobs;Username=jobs;Password=jobs"
dotnet run -- --ui
```

### Commands

Every command needs `JOBS_DB`; the schema is migrated on start.

```
dotnet run                                    scan all enabled profiles (or: dotnet run -- <profile ids>)
dotnet run -- --ui [--lan] [--no-browser]     web UI on :5177 (--lan = all interfaces, auth on)
dotnet run -- --pending [--limit N]           JSON: vacancies waiting for a verdict + the rules to judge them by
dotnet run -- --verdicts-import               read verdicts (JSON) from stdin
dotnet run -- --report [--mark] [--digest]    text report since the last marked one
dotnet run -- --db-migrate                    apply migrations only
```

### AI judging

`node tools/daily-report.mjs` does a whole report run: it fetches `--pending` from the server over SSH, judges
with the locked-down CLI (`tools/judge.mjs`, model `opus` by default, `JUDGE_MODEL` to change), imports the
verdicts and prints the report; `--dry-run` saves nothing. It needs a logged-in Claude Code CLI
(`claude auth login`) and an SSH alias for the server: `JOBS_SSH_HOST` (and `JOBS_SERVER_DIR`) in the environment
or in a git-ignored `tools/local.json`, e.g. `{ "sshHost": "my-vps" }`.

## Production

One small VPS runs `server/compose.yaml`: PostgreSQL (no published port), the UI behind a reverse proxy with
HTTPS, and a `scan` service that cron starts at 09:00, 13:00, 17:00 and 21:00 through `server/scan.sh` (one
scan at a time, a log per run). `server/jobs.sh` is the only entry point the home PC uses over SSH (pending /
verdicts-import / report), and `server/backup-db.sh` keeps 14 days of `pg_dump`s. Secrets (`JOBS_DB_PASSWORD`,
link keys) live in a `.env` next to the compose file, never in the repository.

## Tests

```bash
dotnet test tests/JobsScanner.Tests
node --test tools/
```

Parsing of every source (from saved feeds, no network), salary, tags, matching keys, the profile form,
retries, and the judge's lock-down and validation. The database tests (accounts, matching, the whole
scan → verdict → report flow, AI limits) need a throwaway Postgres; each test creates and drops its own
database:

```powershell
docker run -d --name jobs-scanner-pg-test -e POSTGRES_PASSWORD=test -p 55432:5432 postgres:17-alpine
$env:JOBS_TEST_DB = "Host=localhost;Port=55432;Username=postgres;Password=test;Database=postgres"
dotnet test tests/JobsScanner.Tests
```

Without `JOBS_TEST_DB` they are skipped.

## How each source is queried

Only official or public channels; DOU forbids scraping its pages, so only its RSS is used.

- **DOU** — official RSS (`jobs.dou.ua/vacancies/feeds/`): category, experience, remote and text search
  combine. The latest 50 items per feed.
- **Djinni** — public RSS: remote, primary keyword, experience level. The latest ~100 items; the company is
  only in the title ("Role at Company").
- **robota.ua** — the GraphQL endpoint the site's own SPA uses (anonymous). The only site with a structured
  reservation filter. Not a documented public API, so it can change.
- **work.ua** — no API or feed; server-rendered pages parsed with HtmlAgilityPack, one request per profile,
  within the site's `Crawl-delay`. Currently behind a Cloudflare challenge, so it mostly answers 403.

## Known limitations

- RSS windows (50 / 100 latest items) mean old postings never appear; fine for watching new ones.
- Matching is tuned for precision: the same job with a reworded title stays two cards until someone merges them.
- robota.ua sorts by first publication, so long-lived re-posted vacancies show old dates.
- A Djinni company name that itself contains " at " gets cut (a skipped test documents it).

## Repository layout

| Path | What |
|---|---|
| `Program.cs` | CLI entry point |
| `ScanPipeline.cs`, `Sources/` | the scan and one class per site |
| `Db/` | PostgreSQL: migrations, writer and matching, queries, verdicts, accounts, profiles, scan queue |
| `UiServer.cs`, `UiAuth.cs`, `Api*.cs`, `wwwroot/` | web UI and its JSON API |
| `ReportWriter.cs` | the text report |
| `Tagger.cs` + `tags.json`, `SalaryParser.cs`, `ReservationText.cs`, `VacancyKeys.cs` | text analysis |
| `tools/` | the LLM-judging scripts (Node.js) |
| `docs/internals.md` | maintainer's reference: report, UI actions and API, accounts, tags, per-source details |
| `profiles.json`, `filter-rules.md` | example profiles and AI rules, copied into the DB on the first start |
| `server/` | production: compose file (Postgres + UI + scan), cron scan, report and backup scripts |
| `tests/` | xUnit tests |

## License

MIT, see [LICENSE](LICENSE).
