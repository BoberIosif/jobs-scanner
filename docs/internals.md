# jobs-scanner internals

Reference for maintaining the scanner: details that do not fit the README. Start with `README.md`.

## Data model

| table | what |
|---|---|
| `postings` | one listing on one site (URL is the identity): raw fields, description, tags, `content_hash` / `content_changed` |
| `vacancies` | one real job; several postings (other sites, or the same job in several cities) point to it. Its `status*` columns are frozen since migration 002 (rollback only) |
| `users`, `user_sessions`, `reset_links` | accounts (id 1 = the owner), login sessions, one-time password links; only hashes of passwords and tokens are stored |
| `profiles` | search profiles: owner, title, `config` (what to ask each site), `form` (the simple form it was built from), `rules` (text for the AI) |
| `user_marks` | each person's marks: `applied` / `hidden` / `star` |
| `vacancy_reports` | complaints about vacancies, open until the owner resolves them |
| `scan_requests` | searches waiting to run right after a profile change |
| `posting_profiles` | which profile's search found the listing, first / last seen |
| `source_fetches` | last successful fetch per profile + source. A listing is **active** in a profile when it was in that fetch, so a failing source keeps its previous list instead of emptying it |
| `vacancy_verdicts` | relevance verdict per vacancy and profile: `keep` / `drop` / `check`, priority 1–3, reason, `method` (`ai` / `title-cache` / `manual`), `rules_version` |
| `scan_runs`, `app_state` | scan log with source errors; the report cursor |
| `legacy_seen` | URLs from the old `seen.json` / `status.json` without details, so a returning vacancy keeps its first-seen time and mark |

**Matching** a new listing to a vacancy (`Db/PostingWriter.cs`, keys in `VacancyKeys.cs`), within 60 days:
same normalized title + company (`exact`; legal forms like ТОВ / LLC ignored) → same title words
(`words`: Engineer = Developer = розробник, "(Remote)" / "віддалено" dropped) → trigram similarity ≥ 0.85
with the same company and the same seniority / numbers (`fuzzy`) → for a listing or vacancy without a
company (Djinni RSS): similarity ≥ 0.9, another site, published within 3 days, exactly one candidate.
Otherwise a new vacancy. Wrong matches are fixed by hand in the UI (merge / split, `match_method = manual`).

## AI verdicts

Only profiles with `report: true` and their own rules text are judged; a person other than the owner also needs
AI switched on by the owner, with a daily limit of verdicts per person. Rules and the person's «Про мене» are
edited in the UI. A profile's `rules_version` is a hash of both, so editing one profile's rules re-judges only that
profile's current vacancies. `filter-rules.md` is only the seed for the first start (see Profiles). After each scan, vacancies whose normalized title
already got a firm `keep` / `drop` from the model in the same profile and rules version take it over
(`title-cache`). The rest wait for the scheduled report task: `--pending` → the model judges → `--verdicts-import`
(stale rules versions are skipped, unknown ids / values rejected). `applied` / `hidden` vacancies are never sent.

### Judging without tools (`tools/`, home PC)

`node tools/daily-report.mjs` does the whole report: checks the last scan, fetches `--pending` over SSH, judges, imports
the verdicts, prints the report. Vacancy texts are read only by a `claude -p` with no tools, MCP servers or API key,
started in an empty folder (`tools/judge.mjs`); the startup event is checked and anything else is refused. One call per
profile; ids, profile and rules version are taken from our own data, not from the model. `--dry-run` saves nothing on the
server. It needs the CLI login (`claude auth login`); without it the report still comes, with the new vacancies unjudged.
Tests: `node --test tools/`; `node tools/live-check.mjs` checks the real model on made-up vacancies, one of them
malicious. A scheduled Claude Code task runs it after every scan.

## Report (`--report`)

Covers the owner's profiles only. Built by code, relayed by the scheduled task as is. Per profile, since the last `--mark`: «Нові» (keep / check,
starred first, by priority) with company, cities, salary, the AI reason and one link per site; «Ще не оцінені ШІ»;
«Змінились» (listing text changed); hidden counts; titles the AI dropped; backlog of old unjudged vacancies.
Header: the scans in the period and source errors. `--digest` adds the day's summary (incl. vacancies that
vanished from the feeds); `--with-seen` lists the older relevant ones too. UI-only profiles get one line.

## Review UI (`--ui`)

`wwwroot/index.html` — one responsive page for desktop and phone (`/m` redirects to it), read from disk on
every request. Profile tabs with counts; a card per vacancy with a chip per site (×N when the same job is in
several cities), NEW / changed / vanished / AI-verdict badges, salary, tags. Actions: ✓ applied, ★, ✕ hidden
(with undo), and «⋯» — the vacancy's listings, «відокремити» (split one listing into its own vacancy, which
then goes to the AI again) and «Об'єднати з іншою…» (merge into another card). Filters: view
(active / starred / applied / hidden / all — the last ones include vacancies gone from the feeds), AI verdict
(relevant + unjudged / all / dropped), site, reservation, only new / changed / with salary, search, tags
(all → ✓ only → ✕ hide; `uiHiddenTags` per profile), rubrics. Sort: relevance / date / salary.
Merge and split are for the owner; everybody has «Поскаржитись…» (duplicate, irrelevant, scam, closed, wrong data,
other): "irrelevant" hides the card for that person, the rest goes to the owner's list on `/people`.
API: `GET /api/meta`, `GET /api/vacancies?profile=ID&marked=1`, `POST /api/status {id, status|null, note?}`,
`POST /api/report {id, profile, reason, note}`, `POST /api/merge {from, into}`, `POST /api/split {postingId}`,
`/api/profiles*` (`ApiProfiles.cs`), login / registration / `/api/admin/*` (`ApiAccounts.cs`).

## Tags (`tags.json`)

Listings of profiles with `"tags": ["*"]` (or a list of ids) get tag ids from the rules in `tags.json`
(regexes on the title and on title + full description, plus a "mostly Latin script" check for `english`).
Tags are grouped as bad / good / info and shown as chips; a profile can hide some by default (`uiHiddenTags`).

## UI-only profiles

`"report": false` in a profile = it is scanned and shown in the UI, never judged by the AI, and the report
prints only a one-line summary. Such a profile can be broad (many robota rubrics × several pages). Djinni silently
returns ALL jobs for an unknown `primary_keyword` ("Customer Support", "Operations", "Assistant" are not valid) —
check a keyword before adding it. Direct link to a profile: `/?p=<id>`.

robota options for this: `rubricIds` (one query per rubric), `pages` (40 items per page),
`keywordQueries` (extra keyword searches without the rubric filter).

## Accounts

- **Registration**: one shared link (`/join#TOKEN`), created, replaced or switched off by the owner on `/people`.
  After that: login + password. Forgotten password: a one-time link from the owner (`/reset#TOKEN`, 24 h).
- **Limits**: 2 enabled profiles per person by default; the owner changes it per person. At most 50 accounts.
- **Pause**: a person's profiles are not scanned after 5 days without a visit; a visit resumes them with a search.
  The owner is exempt.
- **Search right away** after creating or changing a profile, or by button: at most once per 10 minutes per person
  (owner exempt). `ScanWorker.cs` inside the UI process runs it; a DB lock keeps it apart from the cron scan.
- **The owner** sees every profile (others' are view-only), can edit them, hand one over with its marks, switch an
  account off, and merge / split cards.
- The owner sets a login and password on `/profiles` after opening the old key link once.

Profile form: the simple one (`ProfileForm.cs` builds the config from direction, words, cities and sites) or the
advanced one (raw JSON). «Перевірити, що знайдеться» asks the sites without saving anything.
A profile may make at most 25 requests per scan; identical requests within 10 minutes are sent once
(`Sources/SharedFetchHandler.cs`). `JOBS_UI_NO_SEARCH=1` turns searches and previews off in the UI
(use it locally, so that job sites are not asked from the home IP).

## Access from the internet (link keys, the older way)

`.env` next to `compose.yaml` (not in the image) holds `UI_OWNER_KEY`, `UI_GUEST_KEY` and
`UI_GUEST_PROFILES`. Open `/?key=<KEY>` once per device — the key
moves into an HttpOnly cookie for a year and the URL is cleaned. Owner = full access. Guest =
read-only: no action buttons (POST → 403), no owner's marks, only `UI_GUEST_PROFILES`.
No valid key or login session → the login page (API: 401). With no keys configured (e.g. `dotnet run -- --ui` locally) auth is off.

## Reservation and salary

Reservation tag (true / false / null = unknown), filterable in the UI. A listing is tagged when its
structured flag says so OR its full description mentions it (`ReservationText.Mentions`: бронювання /
бронюємо / бронь / заброньовані / бронирование / "reservation from mobilization"…, skipping booking context
like "бронювання квитків" and negations like "без бронювання", "не надається"). Per source:
robota.ua — "Бронирование сотрудников" badge + `fullDescription`; DOU — a second query with
"бронювання" added (catches the employer checkbox) + the full RSS description; Djinni — full RSS
description; work.ua — true only for profiles that require reservation (`?deferment=1`), otherwise
unknown. Profiles with `reservation: true` tag everything.

Salary: every source's free-text salary goes through `SalaryParser` into min / max / currency
(`$1500–2500`, `від $6000`, `до $5000`, `50,000–70,000 грн`). DOU carries it inside the RSS title, robota
and work.ua in a field, Djinni's RSS has none. Cross-currency sorting in the UI uses a rough fixed rate.

HTTP: transient failures (network, timeout, 5xx, 429) are retried twice (`Sources/RetryHandler.cs`);
403 / 404 are final.

## Profiles

Profiles live in the DB and are edited on `/profiles`. `profiles.json` and `filter-rules.md` are read once, on the
first start with an empty `profiles` table, as the owner's profiles; later edits of these files change nothing.

Profiles with `cityWhitelist` keep non-remote vacancies only when their location matches one of
the listed cities (exact per-segment match, so "Київ" does not match "Київська область").
Remote-fetched vacancies and vacancies with unknown location always pass. `alsoRemote: true`
adds a remote-anywhere fetch on top of the region-filtered one.

## How each source is queried (verified 2026-07-15)

- **robota.ua** — their SPA GraphQL endpoint `https://dracula.rabota.ua/` (anonymous, open
  introspection). The only site with a real structured reservation filter: `isReservation: true`.
  Remote = `scheduleIds: ["3"]`, IT rubric = `rubrics: [{id: "1", subrubricIds: []}]`,
  no experience = `showOnlyWithoutExperience: true`. Sorted `BY_DATE`, 40 per query.
  Note: internal API — can change or get locked down without notice.
- **work.ua** — no API/RSS; pages are fully server-rendered HTML, parsed with HtmlAgilityPack.
  Reservation = `?deferment=1` (real structured filter), remote = `/jobs-remote[-keywords]/` path.
  robots.txt asks `Crawl-delay: 2`; we do 1 request per profile.
- **DOU** — official RSS `https://jobs.dou.ua/vacancies/feeds/`. Params combine:
  `?remote`, `?search=бронювання` (text search — this is what DOU's own homepage link uses;
  бронювання is an employer checkbox but has no dedicated URL filter), `?category=.NET`,
  `?exp=0-1`. Window: latest 50 items per feed. Direct scraping is prohibited by DOU ToS;
  RSS is the official public channel.
- **Djinni** — public RSS `https://djinni.co/jobs/rss/?employment=remote&primary_keyword=X&exp_level=Y`.
  No reservation filter exists at all, so items are kept only if the full description mentions
  "бронюв". Window: latest ~100 items, no pagination.
- **Jooble** — dropped: official API exists but has no remote/reservation filters and weak
  Ukrainian coverage (no work.ua/robota.ua partnership since 2017).

## Known limitations

- DOU/Djinni RSS windows (50/100 latest) mean very old postings never appear — irrelevant for
  monitoring new ones.
- DOU "бронювання" is full-text search: an occasional false positive is possible.
- Djinni + бронювання yields almost nothing — that's the site, not a bug.
- robota.ua `BY_DATE` sort uses `firstPublishedAt`, so long-lived reposted vacancies show old dates.
- Simple form: robota.ua is narrowed by region only for Kyiv (other cities are filtered after the fetch), Djinni's RSS
  has no city, work.ua is not offered (it answers 403).
- A broad profile sees only the 40 (robota) + 14 (work.ua page 1) newest matches per run.
- Djinni RSS puts the company into the title ("Role at Company"); a company name that itself contains
  " at " gets cut (test `Djinni_keeps_company_names_containing_at`, skipped).
- work.ua answers 403 (Cloudflare challenge on the whole site, also from home); no official feed.
- robota.ua is queried through the site's own GraphQL endpoint, not a documented public API — it can change.
