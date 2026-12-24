using TmsBackend.Update;

namespace TmsBackend.Endpoints;

public static class UpdateEndpoints
{
    public static void MapUpdate(this IEndpointRouteBuilder api)
    {
        api.MapGet("/update/status", (UpdateService updates) => Results.Json(updates.Status));
        api.MapPost("/update/check", (HttpRequest req, UpdateService updates) =>
        {
            if (!updates.Enabled)
                return Results.Json(new { error = "auto update is disabled" }, statusCode: 409);
            updates.CheckNow(applyNow: req.Query["applyNow"] == "true");
            return Results.Json(updates.Status, statusCode: 202);
        });
    }
}
