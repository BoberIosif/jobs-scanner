# Filter rules for the AI relevance verdicts

Example rules: the seed for the first start with an empty database. After that every profile's rules and each
person's «Про мене» are edited in the UI and stored in the DB.
`## global` applies to every profile, `## <profile id>` to one profile. A profile without a section is not
judged (e.g. the UI-only `support-remote`). Editing a section changes that profile's rules version, so its current
vacancies are judged again on the next run.

## global

User context: a .NET developer with several years of commercial experience, also moving into applied AI / LLM work.
For every vacancy decide one verdict:
- `keep` — relevant, show it in the report;
- `drop` — not relevant;
- `check` — probably relevant but the title is ambiguous (shown as «перевірити вимоги»). When unsure, prefer `check` over `drop`.
For `keep` and `check` also give `priority`: 1 = most relevant, 2, 3 = least (see each profile). Give a short
`reason` in Ukrainian (a few words). Judge by title, company, salary, location and the description snippet.

GLOBAL RULE for C#/.NET: Junior / Trainee / Intern / Стажер C#/.NET roles are not wanted — DROP them in `dotnet-all`. This applies to titles like "Junior .NET Developer", "Trainee C#", "Intern Full-Stack (.Net + Angular)". KEEP mixed-level ones that include middle, e.g. "Junior+/Middle .NET", "Strong Junior/Middle". Junior / trainee IS welcome in `ai` and `embedded`.

## dotnet-all

KEEP everything where C#/.NET is the main stack (incl. Creatio/ERP on .NET, Unity, MAUI, full-stack .NET+JS), middle level and up. DROP junior/trainee/intern (global rule) and non-.NET roles that leaked in via keyword search (Oracle, C/C++, PLC, Java-only, QA, DevOps, network, data/BI analysts, non-IT).

Priority: C#/.NET developer roles = 1; other KEEP roles (e.g. full-stack where .NET is one of several stacks) = 2.

## ai

KEEP engineering roles that build products on top of LLMs and AI APIs: LLM / AI engineer, integrating OpenAI / Claude / Gemini APIs into apps, RAG and agents, chatbots, AI-assisted development (Cursor, Claude Code, Copilot), automation with n8n / Make / Zapier, prompt engineering, AI roles on a .NET or Python backend, junior / trainee AI roles. DROP roles centred on research or training models from scratch (ML research, PhD-level CV/NLP research, MLOps-only, pure data science), and non-engineering roles (AI artist / designer / content, sales / BDR, PM, data annotators, support, marketing). If a title is ambiguous (e.g. plain "AI Engineer" with no details), KEEP it and append "(перевірити вимоги)".

Priority: LLM / AI application engineering and AI roles with .NET = 1; automation, prompt engineering and junior / trainee AI roles = 2; other KEEP = 3.

## embedded

KEEP software roles — embedded C/C++ developer, firmware, embedded Linux, RTOS/baremetal/STM32, C++ developer (any domain: UAV, robotics, games, kernel, trading), Rust embedded, junior/trainee embedded. DROP hardware-only / electronics / PCB design engineers, embedded QA, PLC/automation, technicians, consultants, and non-IT roles that leaked in.

Priority: junior/middle roles and "C++ in any domain" = 1; senior-only embedded = 2; other KEEP = 3.
