using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using JobsScanner.Db;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace JobsScanner;

// Who is looking at the page. A guest has no account (UserId 0).
public sealed record Viewer(long UserId, string Login, bool IsAdmin, bool IsGuest)
{
    public static readonly Viewer Owner = new(Accounts.OwnerId, "owner", true, false);
    public static readonly Viewer Guest = new(0, "", false, true);
}

// Access to the UI: a session cookie (login + password, Db/Accounts), or the older link keys:
//   UI_OWNER_KEY      the owner's account
//   UI_GUEST_KEY      read-only: no actions, no marks, only UI_GUEST_PROFILES
//   UI_GUEST_PROFILES comma-separated profile ids a guest may see; unset or "*" = all of the owner's
// Open http://host:port/?key=<KEY> once: the key goes into an HttpOnly cookie (1 year) and the
// browser is redirected to the same URL without it. Without keys only accounts work.
// Auth is off only for a local UI (no --lan) without keys.
public sealed class UiAuth
{
    public const string KeyCookie = "jsk";
    public const string SessionCookie = "jss";
    private const string ViewerKey = "ui-viewer";

    // Reachable without signing in
    private static readonly string[] PublicPaths = ["/login", "/join", "/reset", "/common.css", "/api/login", "/api/register", "/api/reset"];

    private readonly Accounts _accounts;
    private readonly ProfileStore _profiles;
    private readonly ScanQueue _queue;
    private readonly byte[]? _owner;
    private readonly byte[]? _guest;
    private readonly HashSet<string>? _guestProfiles; // null = all of the owner's

    public bool Enabled { get; }

    public UiAuth(VacancyDb db, bool required, string? owner, string? guest, string? guestProfiles)
    {
        _accounts = new Accounts(db);
        _profiles = new ProfileStore(db);
        _queue = new ScanQueue(db);
        _owner = string.IsNullOrWhiteSpace(owner) ? null : Encoding.UTF8.GetBytes(owner.Trim());
        _guest = string.IsNullOrWhiteSpace(guest) ? null : Encoding.UTF8.GetBytes(guest.Trim());
        if (!string.IsNullOrWhiteSpace(guestProfiles) && guestProfiles.Trim() != "*")
            _guestProfiles = guestProfiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Enabled = required || _owner != null || _guest != null;
    }

    public static UiAuth FromEnvironment(VacancyDb db, bool required) => new(db, required,
        Environment.GetEnvironmentVariable("UI_OWNER_KEY"),
        Environment.GetEnvironmentVariable("UI_GUEST_KEY"),
        Environment.GetEnvironmentVariable("UI_GUEST_PROFILES"));

    // Constant-time comparison
    private Viewer? ByKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var k = Encoding.UTF8.GetBytes(key);
        if (_owner != null && CryptographicOperations.FixedTimeEquals(k, _owner)) return Viewer.Owner;
        if (_guest != null && CryptographicOperations.FixedTimeEquals(k, _guest)) return Viewer.Guest;
        return null;
    }

    // The owner sees every profile, a guest the listed ones, a user their own
    public bool MaySee(Viewer viewer, ProfileRow p) =>
        viewer.IsAdmin || (viewer.IsGuest
            ? p.OwnerId == Accounts.OwnerId && _guestProfiles == null || _guestProfiles?.Contains(p.Id) == true
            : p.OwnerId == viewer.UserId);

    public static Viewer Of(HttpContext ctx) => ctx.Items[ViewerKey] as Viewer ?? Viewer.Guest;

    // Behind Caddy the app itself speaks plain HTTP; the proxy reports the original scheme
    private static bool IsHttps(HttpContext ctx) => ctx.Request.IsHttps || ctx.Request.Headers["X-Forwarded-Proto"] == "https";

    private static void SetCookie(HttpContext ctx, string name, string value, TimeSpan life) =>
        ctx.Response.Cookies.Append(name, value, new CookieOptions
        {
            HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = life, Secure = IsHttps(ctx)
        });

    public async Task SignInAsync(HttpContext ctx, long userId)
    {
        SetCookie(ctx, SessionCookie, await _accounts.StartSessionAsync(userId, DateTime.UtcNow), Accounts.SessionLife);
        ctx.Response.Cookies.Delete(KeyCookie);
    }

    public async Task SignOutAsync(HttpContext ctx)
    {
        if (ctx.Request.Cookies[SessionCookie] is { } token) await _accounts.EndSessionAsync(token);
        ctx.Response.Cookies.Delete(SessionCookie);
        ctx.Response.Cookies.Delete(KeyCookie);
    }

    public void UseMiddleware(WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            // Don't leak the URL (it may carry ?key=) to vacancy sites via the Referer header
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";

            if (!Enabled) { ctx.Items[ViewerKey] = Viewer.Owner; await next(); return; }

            var queryKey = ctx.Request.Query["key"].ToString();
            if (queryKey != "" && ByKey(queryKey) != null)
            {
                SetCookie(ctx, KeyCookie, queryKey, TimeSpan.FromDays(365));
                var rest = QueryString.Create(ctx.Request.Query
                    .Where(kv => kv.Key != "key")
                    .SelectMany(kv => kv.Value.Select(v => new KeyValuePair<string, string?>(kv.Key, v))));
                ctx.Response.Redirect(ctx.Request.Path + rest.ToUriComponent());
                return;
            }

            // An account beats an old link key left in the browser
            var user = await _accounts.BySessionAsync(ctx.Request.Cookies[SessionCookie], DateTime.UtcNow);
            var viewer = user != null ? new Viewer(user.Id, user.Login, user.IsOwner, false) : ByKey(ctx.Request.Cookies[KeyCookie]);
            if (viewer == null)
            {
                if (PublicPaths.Contains(ctx.Request.Path.Value)) { await next(); return; }
                if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                else ctx.Response.Redirect("/login");
                return;
            }
            ctx.Items[ViewerKey] = viewer;
            if (user != null && await _accounts.VisitAsync(user.Id, DateTime.UtcNow) && !user.IsOwner)
            {
                // Back after a pause: search for what appeared meanwhile
                var mine = (await _profiles.ListAsync(user.Id)).Where(p => p.Enabled).Select(p => p.Id).ToList();
                if (mine.Count > 0) await _queue.EnqueueAsync(user.Id, mine, DateTime.UtcNow);
            }
            await next();
        });
    }
}

// Counts attempts per key (a login, an address) in a sliding window, in memory. At most maxKeys keys are
// kept: when full, keys whose attempts have all expired are dropped; counters still running are never
// dropped (a flood of made-up keys must not reset a real one), and a new key is blocked until there is room.
public sealed class Throttle(int max, TimeSpan window, int maxKeys = 10_000)
{
    private readonly ConcurrentDictionary<string, List<DateTime>> _hits = new();

    public bool IsBlocked(string key, DateTime now) =>
        _hits.ContainsKey(key) ? Count(key, now) >= max : max <= 0 || IsFull(now);

    public void Hit(string key, DateTime now)
    {
        if (!_hits.ContainsKey(key) && IsFull(now)) return; // blocked anyway, see IsBlocked
        var list = _hits.GetOrAdd(key, _ => []);
        lock (list) list.Add(now);
    }

    // False when the limit is already reached, otherwise counts this attempt
    public bool TryHit(string key, DateTime now)
    {
        if (IsBlocked(key, now)) return false;
        Hit(key, now);
        return true;
    }

    public void Reset(string key) => _hits.TryRemove(key, out _);

    private bool IsFull(DateTime now)
    {
        if (_hits.Count < maxKeys) return false;
        foreach (var (key, list) in _hits)
        {
            bool expired;
            lock (list) expired = list.TrueForAll(t => t < now - window);
            if (expired) _hits.TryRemove(key, out _);
        }
        return _hits.Count >= maxKeys;
    }

    private int Count(string key, DateTime now)
    {
        if (!_hits.TryGetValue(key, out var list)) return 0;
        lock (list)
        {
            list.RemoveAll(t => t < now - window);
            return list.Count;
        }
    }

    // The reverse proxy appends the real client address as the last X-Forwarded-For value. The header is
    // trusted only when the connection comes from a loopback or private address (the proxy, Docker's
    // bridge); a client connecting from a public address can't pick its own address with it.
    public static string ClientAddress(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote != null && IsProxyAddress(remote) &&
            ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',').Last().Trim() is { Length: > 0 } forwarded)
            return forwarded;
        return remote?.ToString() ?? "?";
    }

    internal static bool IsProxyAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6UniqueLocal || address.IsIPv6LinkLocal;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }
}
