using System.Security.Cryptography;
using System.Text;

namespace LLimit;

internal sealed class AdminAuthFilter(IConfiguration cfg) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var adminToken = cfg["LLIMIT_ADMIN_TOKEN"];
        if (string.IsNullOrEmpty(adminToken))
        {
            ctx.HttpContext.Response.StatusCode = 500;
            return new { error = "admin token not configured" };
        }

        var auth = ctx.HttpContext.Request.Headers.Authorization.FirstOrDefault();
        if (auth is null || !auth.StartsWith("Bearer ") ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(auth[7..]),
                Encoding.UTF8.GetBytes(adminToken)))
        {
            ctx.HttpContext.Response.StatusCode = 401;
            return new { error = "unauthorized" };
        }

        return await next(ctx);
    }
}

public static class AdminRoutes
{
    public static void MapAdmin(this WebApplication app)
    {
        var admin = app.MapGroup("/api/v1")
            .AddEndpointFilter<AdminAuthFilter>()
            .WithTags("Admin");

        // Projects
        admin.MapGet("/projects", ListProjects);
        admin.MapPost("/projects", CreateProject);
        admin.MapGet("/projects/{id}", GetProject);
        admin.MapPut("/projects/{id}", UpdateProject);
        admin.MapDelete("/projects/{id}", DeleteProject);

        // Users
        admin.MapGet("/projects/{id}/users", GetProjectUsers);

        // Usage & Logs
        admin.MapGet("/projects/{id}/usage", GetUsage);
        admin.MapGet("/projects/{id}/logs", GetLogs);

        // Pricing
        admin.MapGet("/pricing", GetPricing);
        admin.MapPut("/pricing/{modelPattern}", UpsertPricing);
        admin.MapDelete("/pricing/{modelPattern}", DeletePricing);

        // Diagnostics
        admin.MapGet("/diagnostics", GetDiagnostics);
    }

    // ── Projects ──

    private static IResult ListProjects(Store store)
    {
        var projects = store.GetAllProjects();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var todayCosts = store.GetAllProjectCostsForDate(today);
        var result = projects.Select(p => new
        {
            p.Id, p.Name, p.IsActive,
            p.BudgetDaily, p.DefaultUserBudgetDaily,
            UsageToday = todayCosts.GetValueOrDefault(p.Id)
        });
        return Results.Ok(result);
    }

    private static IResult CreateProject(CreateProjectRequest req, Store store)
    {
        if (string.IsNullOrWhiteSpace(req.Id) || string.IsNullOrWhiteSpace(req.Name))
            return Results.BadRequest(new { error = "id and name are required" });

        try
        {
            var (project, plainKey) = store.CreateProject(req.Id, req.Name,
                req.BudgetDaily, req.DefaultUserBudgetDaily);

            return Results.Created($"/api/v1/projects/{project.Id}", new
            {
                project.Id, project.Name, ApiKey = plainKey,
                project.BudgetDaily, project.DefaultUserBudgetDaily
            });
        }
        catch (Exception ex) when (ex.Message.Contains("UNIQUE"))
        {
            return Results.Conflict(new { error = "project id or api key already exists" });
        }
    }

    private static IResult GetProject(string id, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var todayCost = store.GetProjectCostForDate(id, today);

        return Results.Ok(new
        {
            project.Id, project.Name, project.IsActive,
            project.BudgetDaily, project.DefaultUserBudgetDaily,
            project.CreatedAt, project.UpdatedAt,
            UsageToday = todayCost
        });
    }

    private static IResult UpdateProject(string id, UpdateProjectRequest req, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        store.UpdateProject(id, req.Name, req.BudgetDaily, req.DefaultUserBudgetDaily, req.IsActive);
        return Results.Ok(store.GetProject(id));
    }

    private static IResult DeleteProject(string id, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        store.DeactivateProject(id);
        return Results.Ok(new { message = "project deactivated" });
    }

    // ── Users ──

    private static IResult GetProjectUsers(string id, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        var users = store.GetProjectUsers(id);
        return Results.Ok(users.Select(u => new { u.UserId, u.TodayCost }));
    }

    // ── Usage & Logs ──

    private static IResult GetUsage(string id, [AsParameters] UsageQuery q, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        var fromDate = q.From is not null && DateOnly.TryParse(q.From, out var fd) ? fd : (DateOnly?)null;
        var toDate = q.To is not null && DateOnly.TryParse(q.To, out var td) ? td : (DateOnly?)null;
        var usage = store.GetUsage(id, fromDate, toDate);
        return Results.Ok(usage);
    }

    private static IResult GetLogs(string id, [AsParameters] LogsQuery q, Store store)
    {
        var project = store.GetProject(id);
        if (project is null) return Results.NotFound(new { error = "project not found" });

        var logs = store.GetLogs(id, q.User, q.Model, q.Page ?? 1, q.per_page ?? 50);
        return Results.Ok(logs);
    }

    // ── Pricing ──

    private static IResult GetPricing(Store store, PricingTable pricing)
    {
        var adminOverrides = store.GetAllPricing();
        var adminSet = new HashSet<string>(adminOverrides.Select(o => o.ModelPattern), StringComparer.OrdinalIgnoreCase);
        var allPrices = pricing.GetAllPrices();

        var result = allPrices.Select(kv => new
        {
            Model = kv.Key,
            InputPerMillion = kv.Value.InputPerToken * 1_000_000,
            OutputPerMillion = kv.Value.OutputPerToken * 1_000_000,
            Source = adminSet.Contains(kv.Key) ? "admin" : "litellm"
        }).OrderBy(x => x.Model);

        return Results.Ok(result);
    }

    private static IResult UpsertPricing(string modelPattern, UpsertPricingRequest req, Store store, PricingTable pricing)
    {
        store.UpsertPricing(modelPattern, req.InputPerMillion, req.OutputPerMillion);
        pricing.ApplyAdminOverrides(store);
        return Results.Ok(new { message = "pricing updated", modelPattern });
    }

    private static async Task<IResult> DeletePricing(string modelPattern, Store store, PricingTable pricing, IHttpClientFactory factory)
    {
        store.DeletePricing(modelPattern);
        // Reload full pricing to remove the override and revert to LiteLLM
        try
        {
            using var http = factory.CreateClient();
            await pricing.LoadFromLiteLlmAsync(http, store);
        }
        catch (Exception)
        {
            // LiteLLM fetch failed — at least re-apply overrides from DB to remove the deleted one
            pricing.ApplyAdminOverrides(store);
        }
        return Results.Ok(new { message = "pricing override removed, reverting to LiteLLM", modelPattern });
    }

    // ── Diagnostics ──

    private static IResult GetDiagnostics(PricingTable pricing)
    {
        return Results.Ok(new
        {
            unknown_models = Diagnostics.UnknownModels.ToDictionary(kv => kv.Key, kv => kv.Value),
            unknown_model_hits = Diagnostics.UnknownModelHits,
            async_failures = Diagnostics.AsyncFailures,
            pricing_refresh_failures = Diagnostics.PricingRefreshFailures,
            pricing_last_refreshed = pricing.LastRefreshed.ToString("o"),
            pricing_source = "litellm",
            uptime_seconds = (long)(DateTime.UtcNow - Diagnostics.StartedAt).TotalSeconds
        });
    }
}

// ── Request DTOs ──

public record CreateProjectRequest(string Id, string Name,
    double? BudgetDaily = null, double? DefaultUserBudgetDaily = null);

public record UpdateProjectRequest(string? Name = null,
    double? BudgetDaily = null, double? DefaultUserBudgetDaily = null,
    bool? IsActive = null);

public record UpsertPricingRequest(double InputPerMillion, double OutputPerMillion);

// ── Query parameter records ([AsParameters]) ──

internal record UsageQuery(string? Period, string? From, string? To);

internal record LogsQuery(string? User, string? Model, int? Page, int? per_page);
