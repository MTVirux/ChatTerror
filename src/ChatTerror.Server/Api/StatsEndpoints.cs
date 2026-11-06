using ChatTerror.Server.Usage;
using Microsoft.Extensions.Options;

namespace ChatTerror.Server.Api;

public static class StatsEndpoints
{
    // Unauthenticated because it only holds whole-hour totals, nothing tied to an install or device.
    public static void MapStatsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/stats", (HttpContext context, UsageService usage, IOptions<RelayOptions> options) =>
        {
            if (!options.Value.PublicStats)
                return AuthHelpers.Error(StatusCodes.Status404NotFound, "statsDisabled");

            context.Response.Headers.CacheControl = "public, max-age=60";
            return Results.Ok(usage.Snapshot);
        }).RequireRateLimiting(RequestLimits.StatsPolicy);
    }
}
