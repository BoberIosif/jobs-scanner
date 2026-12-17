using System.Text.Json;
using JobsScanner.Db;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace JobsScanner;

// Search profiles: list, create, edit, pause, delete, "search now", preview; the owner can also hand one over
public static class ApiProfiles
{
    // form = the simple mode, config = the advanced one (exactly one of them)
    private record ProfileRequest(string? Title, ProfileForm? Form, JsonElement? Config, string? Rules);
    private record EnabledRequest(bool Enabled);
    private record TransferRequest(long UserId);

    public static void Map(WebApplication app, VacancyDb db, ScanWorker worker, JsonSerializerOptions json)
    {
        var store = new ProfileStore(db);
        var queue = new ScanQueue(db);
        var accounts = new Accounts(db);
        var previews = new Throttle(5, TimeSpan.FromMinutes(10));
        var group = app.MapGroup("/api/profiles").AddEndpointFilter(async (ctx, next) =>
            UiAuth.Of(ctx.HttpContext).IsGuest ? Results.StatusCode(StatusCodes.Status403Forbidden) : await next(ctx));

        // The viewer's own profile, or anyone's for the owner
        async Task<ProfileRow?> Find(string id, HttpContext ctx)
        {
            var viewer = UiAuth.Of(ctx);
            var row = await store.GetAsync(id);
            return row != null && (viewer.IsAdmin || row.OwnerId == viewer.UserId) ? row : null;
        }

        group.MapGet("", async (HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            var user = await accounts.GetAsync(viewer.UserId);
            var scans = await queue.StatesAsync();
            return Results.Json(new
            {
                Limit = user?.ProfileLimit,
                AiEnabled = viewer.IsAdmin || user?.AiEnabled == true,
                viewer.IsAdmin,
                ProfileLimits.MaxRequests, ProfileForm.MaxKeywords, ProfileForm.MaxCities,
                Directions = ProfileForm.Directions.Select(d => new { d.Id, d.Label, d.Words, d.It, Djinni = d.It || d.Djinni != null }),
                Profiles = (await store.ListAsync(viewer.UserId)).Select(p => Dto(p, scans))
            }, json);
        });

        group.MapGet("/{id}", async (string id, HttpContext ctx) =>
            await Find(id, ctx) is { } row ? Results.Json(Dto(row, await queue.StatesAsync()), json) : Results.NotFound());

        group.MapPost("", async (ProfileRequest req, HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            var (profile, error) = Read(req, existing: null, isOwner: viewer.IsAdmin);
            if (error != null) return ApiAccounts.Problem(error);
            var id = await store.CreateAsync(viewer.UserId, profile!.Title, profile, req.Form, profile.Rules);
            if (id == null) return ApiAccounts.Problem("Ліміт профілів вичерпано. Вимкни або видали інший профіль.");
            var at = await queue.EnqueueAsync(viewer.UserId, [id], DateTime.UtcNow);
            return Results.Json(new { id, searchAt = at }, json);
        });

        group.MapPut("/{id}", async (string id, ProfileRequest req, HttpContext ctx) =>
        {
            if (await Find(id, ctx) is not { } row) return Results.NotFound();
            var old = row.ToProfile();
            var (profile, error) = Read(req, old, isOwner: row.OwnerId == Accounts.OwnerId);
            if (error != null) return ApiAccounts.Problem(error);
            await store.UpdateAsync(id, profile!.Title, profile, req.Form, profile.Rules);
            // A new title or new rules need no new search
            DateTime? at = row.Enabled && Search(profile) != Search(old)
                ? await queue.EnqueueAsync(UiAuth.Of(ctx).UserId, [id], DateTime.UtcNow) : null;
            return Results.Json(new { id, searchAt = at }, json);
        });

        group.MapPost("/{id}/enabled", async (string id, EnabledRequest req, HttpContext ctx) =>
        {
            if (await Find(id, ctx) is not { } row) return Results.NotFound();
            if (row.Enabled == req.Enabled) return Results.Ok(new { id });
            if (!await store.SetEnabledAsync(id, row.OwnerId, req.Enabled))
                return ApiAccounts.Problem("Ліміт профілів вичерпано. Вимкни або видали інший профіль.");
            if (req.Enabled) await queue.EnqueueAsync(UiAuth.Of(ctx).UserId, [id], DateTime.UtcNow);
            return Results.Ok(new { id });
        });

        group.MapPost("/{id}/scan", async (string id, HttpContext ctx) =>
        {
            if (await Find(id, ctx) is not { } row) return Results.NotFound();
            if (!row.Enabled) return ApiAccounts.Problem("Профіль вимкнено.");
            return Results.Json(new { id, searchAt = await queue.EnqueueAsync(UiAuth.Of(ctx).UserId, [id], DateTime.UtcNow) }, json);
        });

        group.MapDelete("/{id}", async (string id, HttpContext ctx) =>
        {
            if (await Find(id, ctx) is null) return Results.NotFound();
            await store.DeleteAsync(id);
            return Results.Ok(new { id });
        });

        group.MapPost("/preview", async (ProfileRequest req, HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            var (profile, error) = Read(req with { Title = req.Title is { Length: > 0 } ? req.Title : "preview" }, null, viewer.IsAdmin);
            if (error != null) return ApiAccounts.Problem(error);
            if (!viewer.IsAdmin && !previews.TryHit(viewer.UserId.ToString(), DateTime.UtcNow))
                return ApiAccounts.Problem("Забагато перевірок. Спробуй за кілька хвилин.");
            return Results.Json(new { Requests = ProfileLimits.Requests(profile!), Sources = await worker.PreviewAsync(profile!) }, json);
        });

        group.MapPost("/{id}/owner", async (string id, TransferRequest req, HttpContext ctx) =>
            !UiAuth.Of(ctx).IsAdmin ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : await store.TransferAsync(id, req.UserId) ? Results.Ok(new { id }) : Results.NotFound());
    }

    private static string Search(Profile p)
    {
        var copy = JsonSerializer.Deserialize<Profile>(ProfileStore.Serialize(p))!;
        copy.Id = copy.Title = "";
        copy.Enabled = true;
        copy.Tags = copy.UiHiddenTags = null;
        copy.Report = true;
        return ProfileStore.Serialize(copy);
    }

    // The checked profile from a request, or what is wrong with it
    private static (Profile? Profile, string? Error) Read(ProfileRequest req, Profile? existing, bool isOwner)
    {
        var title = (req.Title ?? "").Trim();
        if (title.Length is 0 or > ProfileLimits.MaxTitleLength) return (null, $"Назва: від 1 до {ProfileLimits.MaxTitleLength} символів.");
        var rules = (req.Rules ?? "").Replace("\r\n", "\n").Trim();
        if (rules.Length > ProfileLimits.MaxRulesLength) return (null, "Текст «що підходить» задовгий.");
        if (req.Form == null == (req.Config == null)) return (null, "Немає налаштувань пошуку.");

        Profile profile;
        if (req.Form != null)
        {
            if (req.Form.Normalize() is { Count: > 0 } wrong) return (null, string.Join(" ", wrong));
            profile = req.Form.Build();
            // The form knows nothing about these
            if (existing != null)
            {
                profile.Tags = existing.Tags;
                profile.UiHiddenTags = existing.UiHiddenTags;
                profile.Report = existing.Report;
            }
        }
        else
            try { profile = req.Config!.Value.Deserialize<Profile>() ?? new Profile(); }
            catch (JsonException) { return (null, "Налаштування мають неправильний формат."); }

        if (ProfileLimits.Validate(profile, isOwner) is { Count: > 0 } errors) return (null, string.Join(" ", errors));
        profile.Title = title;
        profile.Rules = rules;
        return (profile, null);
    }

    private static object Dto(ProfileRow p, Dictionary<string, ScanQueue.State> scans)
    {
        var profile = p.ToProfile();
        var scan = scans.GetValueOrDefault(p.Id);
        return new
        {
            p.Id, p.Title, p.Enabled, p.Paused, p.Rules, p.OwnerId, p.OwnerLogin, profile.Judged,
            Requests = ProfileLimits.Requests(profile),
            Form = p.Form == null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(p.Form),
            Config = JsonSerializer.Deserialize<JsonElement>(p.Config),
            Scan = scan == null ? null : new
            {
                State = scan.FinishedAt != null ? "done" : scan.StartedAt != null ? "running" : "waiting",
                scan.NotBefore, scan.FinishedAt, scan.Error
            }
        };
    }
}
