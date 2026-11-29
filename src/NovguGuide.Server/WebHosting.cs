using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;

namespace NovguGuide.Server;

/// <summary>
/// Один домен для веб-приложения и API: статика из Server:WebRoot на корне с SPA-fallback на index.html;
/// /api, /health, /openapi — сервер. Адрес клиента — из X-Forwarded-For только от доверенного прокси (Server:TrustedProxies,
/// по умолчанию NPMplus 10.10.10.3), иначе лимит 60/мин считался бы общим на всех. CORS — только в Development для Vite.
/// </summary>
public static class WebHosting
{
    public const string DevCorsPolicy = "dev-vite";
    public static readonly string[] DefaultTrustedProxies = ["10.10.10.3"];
    static readonly string[] ServerPrefixes = ["/api", "/health", "/openapi"];

    public static void AddServices(WebApplicationBuilder builder)
    {
        var proxies = builder.Configuration.GetSection("Server:TrustedProxies").Get<string[]>() is { Length: > 0 } p ? p : DefaultTrustedProxies;
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var s in proxies)
                if (IPAddress.TryParse(s, out var ip))
                {
                    o.KnownProxies.Add(ip);
                    // Kestrel со сдвоенным сокетом видит IPv4 как ::ffff:a.b.c.d
                    if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) o.KnownProxies.Add(ip.MapToIPv6());
                }
        });
        if (builder.Environment.IsDevelopment())
        {
            var origins = builder.Configuration.GetSection("Server:DevCorsOrigins").Get<string[]>() is { Length: > 0 } d ? d : ["http://localhost:5173"];
            builder.Services.AddCors(c => c.AddPolicy(DevCorsPolicy, b => b.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()
                .WithExposedHeaders("Retry-After")));
        }
    }

    /// <summary>Первым в конвейере: дальше (лимит, логи) уже виден адрес клиента.</summary>
    public static void UseForwarded(WebApplication app)
    {
        app.UseForwardedHeaders();
        if (app.Environment.IsDevelopment()) app.UseCors(DevCorsPolicy);
    }

    /// <summary>Каталог статики или null, если не задан или не существует.</summary>
    public static PhysicalFileProvider? WebRoot(WebApplication app)
    {
        var root = app.Configuration["Server:WebRoot"];
        if (string.IsNullOrWhiteSpace(root)) return null;
        if (!Path.IsPathRooted(root)) root = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, root));
        if (!Directory.Exists(root)) { app.Logger.LogWarning("Server:WebRoot не найден — статика не раздаётся"); return null; }
        return new PhysicalFileProvider(root);
    }

    public static bool IsServerPath(PathString path) => ServerPrefixes.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));

    public static void UseStatic(WebApplication app, PhysicalFileProvider files)
    {
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            OnPrepareResponse = c =>
            {
                // хэшированные сборкой файлы — навсегда; оболочка и service worker — всегда свежие
                c.Context.Response.Headers.CacheControl = c.Context.Request.Path.StartsWithSegments("/assets")
                    ? "public, max-age=31536000, immutable"
                    : "no-cache";
            },
        });
    }

    /// <summary>SPA-fallback: любой GET не к серверу → index.html; неизвестный путь сервера → 404 в формате ошибок.</summary>
    public static void MapFallback(WebApplication app, PhysicalFileProvider? files)
    {
        // {*path:nonfile}: пути с расширением (assets/x.js) не перехватываются — их отдаёт UseStaticFiles
        app.MapFallback("{*path:nonfile}", async ctx =>
        {
            var index = files?.GetFileInfo("index.html");
            if (IsServerPath(ctx.Request.Path) || index is not { Exists: true } || !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method))
            {
                if (ctx.Request.Path.StartsWithSegments("/api/v1") || ctx.Request.Path.StartsWithSegments("/health")) ctx.Items[V1.V1Endpoints.ItemKey] = true;
                await Problems.WriteAsync(ctx, 404, "not_found", "Нет такого адреса.", null);
                return;
            }
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(index);
        }).ExcludeFromDescription();
    }
}
