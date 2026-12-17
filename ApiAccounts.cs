using System.Text.Json;
using JobsScanner.Db;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace JobsScanner;

// Sign-in, registration, password; the owner's "people" page with links, switches and complaints
public static class ApiAccounts
{
    private record LoginRequest(string? Login, string? Password);
    private record RegisterRequest(string? Token, string? Login, string? Password);
    private record ResetRequest(string? Token, string? Password);
    private record AccountRequest(string? Login, string? CurrentPassword, string? NewPassword, string? About);
    private record UserRequest(int ProfileLimit, bool AiEnabled, int AiDailyLimit, bool Disabled);
    private record LinkRequest(bool On);

    public static IResult Problem(string message) => Results.Json(new { error = message }, statusCode: StatusCodes.Status400BadRequest);

    public static void Map(WebApplication app, VacancyDb db, UiAuth auth, JsonSerializerOptions json)
    {
        var accounts = new Accounts(db);
        var reports = new VacancyReports(db);
        var profiles = new ProfileStore(db);
        // Wrong passwords per login + address, per login from anywhere and per address (each attempt costs
        // a PBKDF2 hash); sign-ups and resets per address
        var perLoginAddress = new Throttle(8, TimeSpan.FromMinutes(15));
        var perLogin = new Throttle(40, TimeSpan.FromMinutes(15));
        var perLoginFrom = new Throttle(30, TimeSpan.FromMinutes(15));
        var perAddress = new Throttle(20, TimeSpan.FromHours(1));

        app.MapPost("/api/login", async (LoginRequest req, HttpContext ctx) =>
        {
            var now = DateTime.UtcNow;
            var login = (req.Login ?? "").Trim().ToLowerInvariant();
            if (login.Length > 60 || req.Password?.Length > 200) return Problem("Невірний логін або пароль.");
            var address = Throttle.ClientAddress(ctx);
            var both = login + " " + address;
            if (perLoginFrom.IsBlocked(address, now) || perLoginAddress.IsBlocked(both, now) || perLogin.IsBlocked(login, now))
                return Problem("Забагато спроб. Спробуй через 15 хвилин.");
            if (await accounts.LoginAsync(login, req.Password) is not { } id)
            {
                perLoginFrom.Hit(address, now);
                perLoginAddress.Hit(both, now);
                perLogin.Hit(login, now);
                return Problem("Невірний логін або пароль.");
            }
            perLoginAddress.Reset(both);
            await auth.SignInAsync(ctx, id);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/register", async (RegisterRequest req, HttpContext ctx) =>
        {
            if (!perAddress.TryHit(Throttle.ClientAddress(ctx), DateTime.UtcNow)) return Problem("Забагато спроб. Спробуй за годину.");
            var (id, error) = await accounts.RegisterAsync(req.Token, req.Login, req.Password);
            if (id == null) return Problem(error!);
            await auth.SignInAsync(ctx, id.Value);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/reset", async (ResetRequest req, HttpContext ctx) =>
        {
            if (!perAddress.TryHit(Throttle.ClientAddress(ctx), DateTime.UtcNow)) return Problem("Забагато спроб. Спробуй за годину.");
            var (id, error) = await accounts.ResetAsync(req.Token, req.Password, DateTime.UtcNow);
            if (id == null) return Problem(error!);
            await auth.SignInAsync(ctx, id.Value);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/logout", async (HttpContext ctx) =>
        {
            await auth.SignOutAsync(ctx);
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/account", async (HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            if (viewer.IsGuest || await accounts.GetAsync(viewer.UserId) is not { } u) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Json(new
            {
                u.Login, u.IsOwner, u.HasPassword, u.ProfileLimit, AiEnabled = u.IsOwner || u.AiEnabled, About = u.RulesGlobal
            }, json);
        });

        app.MapPost("/api/account", async (AccountRequest req, HttpContext ctx) =>
        {
            var viewer = UiAuth.Of(ctx);
            if (viewer.IsGuest || await accounts.GetAsync(viewer.UserId) is not { } u) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (req.About?.Length > ProfileLimits.MaxRulesLength) return Problem("Текст про себе задовгий.");
            if (req.Login != null && Accounts.CheckLogin(req.Login) is { } badLogin) return Problem(badLogin);
            if (req.NewPassword != null && Accounts.CheckPassword(req.NewPassword) is { } badPassword) return Problem(badPassword);
            // The first password needs no old one: the owner comes in with the link key then
            if (req.NewPassword != null && u.HasPassword)
            {
                var key = "password " + u.Id;
                if (perLoginAddress.IsBlocked(key, DateTime.UtcNow)) return Problem("Забагато спроб. Спробуй через 15 хвилин.");
                if (!await accounts.PasswordMatchesAsync(u.Id, req.CurrentPassword ?? ""))
                {
                    perLoginAddress.Hit(key, DateTime.UtcNow);
                    return Problem("Поточний пароль невірний.");
                }
            }
            if (req.Login != null && !await accounts.RenameAsync(u.Id, req.Login)) return Problem("Такий логін уже зайнятий.");
            if (req.About != null) await accounts.SetGlobalRulesAsync(u.Id, req.About.Replace("\r\n", "\n").Trim());
            if (req.NewPassword != null)
            {
                await accounts.SetPasswordAsync(u.Id, req.NewPassword);
                await auth.SignInAsync(ctx, u.Id);
            }
            return Results.Ok(new { ok = true });
        });

        // ---- the owner only

        var admin = app.MapGroup("/api/admin").AddEndpointFilter(async (ctx, next) =>
            UiAuth.Of(ctx.HttpContext).IsAdmin ? await next(ctx) : Results.StatusCode(StatusCodes.Status403Forbidden));

        admin.MapGet("/people", async () =>
        {
            var all = (await profiles.ListAsync()).ToLookup(p => p.OwnerId);
            return Results.Json(new
            {
                RegisterToken = await accounts.RegisterTokenAsync(),
                Accounts.PauseAfterDays,
                Reasons = VacancyReports.Reasons.Select(r => new { r.Id, r.Label }),
                Reports = await reports.OpenAsync(),
                Users = (await accounts.ListAsync()).Select(u => new
                {
                    u.Id, u.Login, u.IsOwner, u.Disabled, u.HasPassword, u.ProfileLimit, u.AiEnabled, u.AiDailyLimit, u.CreatedAt, u.LastVisitAt,
                    Profiles = all[u.Id].Select(p => new { p.Id, p.Title, p.Enabled, p.Paused, Requests = ProfileLimits.Requests(p.ToProfile()) })
                })
            }, json);
        });

        admin.MapPost("/people/{id:long}", async (long id, UserRequest req) =>
            req.ProfileLimit is < 0 or > 50 || req.AiDailyLimit is < 0 or > 1000 ? Problem("Ліміт поза межами.")
            : await accounts.UpdateAsync(id, req.ProfileLimit, req.AiEnabled, req.AiDailyLimit, req.Disabled)
                ? Results.Ok(new { ok = true }) : Results.NotFound());

        admin.MapPost("/people/{id:long}/reset-link", async (long id) =>
            await accounts.CreateResetLinkAsync(id, DateTime.UtcNow) is { } token ? Results.Ok(new { token }) : Results.NotFound());

        admin.MapPost("/register-link", async (LinkRequest req) => Results.Ok(new { token = await accounts.SetRegisterLinkAsync(req.On) }));

        admin.MapPost("/reports/{id:long}/resolve", async (long id) =>
            await reports.ResolveAsync(id, DateTime.UtcNow) ? Results.Ok(new { ok = true }) : Results.NotFound());
    }
}
