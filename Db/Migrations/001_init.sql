-- Unified vacancy model: one `vacancies` row per real job, one `postings` row per site listing of it.
-- See docs/redesign-plan.md.

create extension if not exists pg_trgm;

-- One real job, possibly listed on several sites (or in several cities). The user's mark lives here.
create table vacancies (
    id              bigserial primary key,
    title           text        not null,
    company         text        not null default '',
    -- VacancyKeys: title_norm = letters/digits only (exact key); title_words = words with synonyms
    -- folded and noise words dropped (fuzzy key); company_key = company without legal forms
    title_norm      text        not null,
    title_words     text        not null,
    company_key     text        not null default '',
    first_seen      timestamptz not null,
    last_seen       timestamptz not null,
    status          text        check (status in ('applied', 'hidden', 'star')),
    status_at       timestamptz,
    status_note     text
);
create index vacancies_exact on vacancies (title_norm, company_key);
create index vacancies_words on vacancies (title_words, company_key);
create index vacancies_words_trgm on vacancies using gin (title_words gin_trgm_ops);

-- One listing on one site. The URL identifies it (DOU utm tail already stripped by the source).
create table postings (
    id              bigserial primary key,
    vacancy_id      bigint      not null references vacancies (id),
    source          text        not null,
    url             text        not null unique,
    title           text        not null,
    company         text        not null default '',
    location        text        not null default '',
    salary          text        not null default '',
    salary_min      numeric,
    salary_max      numeric,
    salary_currency text,
    published       timestamptz,
    reservation     boolean,
    description     text        not null default '',
    -- sha256 of the visible fields + description ('' = unknown, imported); a change marks the listing as edited
    content_hash    text        not null,
    content_changed timestamptz,
    rubrics         text[]      not null default '{}',
    tags            text[]      not null default '{}',
    first_seen      timestamptz not null,
    last_seen       timestamptz not null,
    -- how the listing got its vacancy: new | exact | words | fuzzy | manual
    match_method    text        not null,
    match_score     real
);
create index postings_vacancy on postings (vacancy_id);

-- Which profile's search found the listing (one listing can show up in several profiles)
create table posting_profiles (
    posting_id      bigint      not null references postings (id) on delete cascade,
    profile_id      text        not null,
    first_seen      timestamptz not null,
    last_seen       timestamptz not null,
    primary key (posting_id, profile_id)
);
create index posting_profiles_profile on posting_profiles (profile_id, last_seen);

-- Last successful fetch of each source for each profile. A listing is "active" in a profile when it
-- was seen in that fetch; a failed source keeps its previous listings active instead of dropping them.
create table source_fetches (
    profile_id      text        not null,
    source          text        not null,
    last_ok_at      timestamptz,
    last_error      text,
    last_error_at   timestamptz,
    primary key (profile_id, source)
);

-- Relevance verdict per vacancy and profile (AI, title cache or the user)
create table vacancy_verdicts (
    vacancy_id      bigint      not null references vacancies (id) on delete cascade,
    profile_id      text        not null,
    verdict         text        not null check (verdict in ('keep', 'drop', 'check')),
    -- 1 = most relevant; orders the report and the UI inside a profile
    priority        smallint,
    reason          text,
    method          text        not null check (method in ('ai', 'title-cache', 'manual')),
    model           text,
    rules_version   text        not null,
    judged_at       timestamptz not null,
    primary key (vacancy_id, profile_id)
);

-- seen.json / status.json entries that have no listing details (vacancies gone before the move to the DB).
-- Consulted when such a URL shows up again, so it keeps its first-seen time and the user's mark.
create table legacy_seen (
    url             text        primary key,
    first_seen      timestamptz not null,
    status          text,
    status_at       timestamptz,
    status_note     text
);

create table scan_runs (
    id              bigserial primary key,
    started_at      timestamptz not null,
    finished_at     timestamptz,
    profiles        text[]      not null default '{}',
    postings_seen   int         not null default 0,
    postings_new    int         not null default 0,
    vacancies_new   int         not null default 0,
    -- [{ "profile": "...", "source": "...", "error": "..." }]
    errors          jsonb       not null default '[]'
);

-- Small key/value state, e.g. the report cursor ("report_cursor" = when the last report was marked)
create table app_state (
    key             text        primary key,
    value           text        not null
);
