-- Accounts, profiles in the DB, per-user marks, vacancy reports, on-demand scans.

create table users (
    id              bigserial primary key,
    login           text        not null,
    login_key       text        not null unique,
    -- null = no password yet (the owner before their first one; they still get in with UI_OWNER_KEY)
    password_hash   text,
    role            text        not null default 'user' check (role in ('owner', 'user')),
    disabled        boolean     not null default false,
    -- active profiles allowed; null = no limit
    profile_limit   int         default 2,
    -- AI verdicts for this user's profiles, and how many per day
    ai_enabled      boolean     not null default false,
    ai_daily_limit  int         not null default 50,
    -- "about me" text, sent to the judging model with every profile of the user
    rules_global    text        not null default '',
    created_at      timestamptz not null default now(),
    last_visit_at   timestamptz not null default now()
);
insert into users (id, login, login_key, role, profile_limit, ai_enabled) values (1, 'owner', 'owner', 'owner', null, true);
select setval('users_id_seq', 1);

create table user_sessions (
    token_hash      text        primary key,
    user_id         bigint      not null references users (id) on delete cascade,
    created_at      timestamptz not null,
    expires_at      timestamptz not null
);
create index user_sessions_user on user_sessions (user_id);

-- One-time password reset links issued by the owner
create table reset_links (
    token_hash      text        primary key,
    user_id         bigint      not null references users (id) on delete cascade,
    expires_at      timestamptz not null,
    used_at         timestamptz
);

create table profiles (
    id              text        primary key,
    owner_id        bigint      not null references users (id),
    title           text        not null,
    enabled         boolean     not null default true,
    -- the Profile object the sources read (Models.cs)
    config          jsonb       not null,
    -- the simple form it was built from; null = edited in the advanced mode
    form            jsonb,
    -- relevance rules for the AI verdicts; '' = never judged
    rules           text        not null default '',
    position        int         not null default 0,
    created_at      timestamptz not null default now(),
    updated_at      timestamptz not null default now()
);
create index profiles_owner on profiles (owner_id);

-- applied / hidden / star, separate for every user. vacancies.status* are no longer written
-- (kept as they were at the migration, for a rollback).
create table user_marks (
    user_id         bigint      not null references users (id) on delete cascade,
    vacancy_id      bigint      not null references vacancies (id) on delete cascade,
    status          text        not null check (status in ('applied', 'hidden', 'star')),
    status_at       timestamptz not null,
    note            text,
    primary key (user_id, vacancy_id)
);
insert into user_marks (user_id, vacancy_id, status, status_at, note)
select 1, id, status, coalesce(status_at, now()), status_note from vacancies where status is not null;

create table vacancy_reports (
    id              bigserial primary key,
    user_id         bigint      not null references users (id) on delete cascade,
    vacancy_id      bigint      not null references vacancies (id) on delete cascade,
    profile_id      text        not null,
    reason          text        not null check (reason in ('duplicate', 'irrelevant', 'scam', 'closed', 'wrong_data', 'other')),
    note            text        not null default '',
    created_at      timestamptz not null,
    resolved_at     timestamptz
);
create index vacancy_reports_open on vacancy_reports (created_at) where resolved_at is null;

-- Searches asked for from the UI (a new / edited profile, "search now", a return after a pause)
create table scan_requests (
    id              bigserial primary key,
    profile_id      text        not null references profiles (id) on delete cascade,
    user_id         bigint      not null references users (id) on delete cascade,
    requested_at    timestamptz not null,
    not_before      timestamptz not null,
    started_at      timestamptz,
    finished_at     timestamptz,
    error           text
);
create unique index scan_requests_waiting on scan_requests (profile_id) where started_at is null;
