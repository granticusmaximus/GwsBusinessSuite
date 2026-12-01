using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.AspNetCore.Components;

namespace GwsBusinessSuite.Web;

public static class WorldNewsSharedPdfEndpoints
{
    public static string PublicUrl(string token, IConfiguration configuration, IWebHostEnvironment environment, NavigationManager navigation)
    {
        var configured = configuration["Canvas:PublicBaseUrl"]?.Trim().TrimEnd('/');
        var baseUrl = environment.IsDevelopment() || string.IsNullOrWhiteSpace(configured)
            ? navigation.BaseUri.TrimEnd('/') : configured;
        return $"{baseUrl}/world-news/shared/{token}.pdf";
    }

    public static void MapWorldNewsSharedPdf(this WebApplication app)
    {
        app.MapGet("/world-news/shared/{token}.pdf", (string token, HttpContext context, WorldNewsService news) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            var file = news.Store.SharedPdf(token);
            if (file is null) return Results.NotFound();
            context.Response.Headers.ContentDisposition = "inline; filename=\"world-news-report.pdf\"";
            return Results.File(file.Pdf, "application/pdf");
        }).AllowAnonymous().RequireRateLimiting("public-read");
    }
}
