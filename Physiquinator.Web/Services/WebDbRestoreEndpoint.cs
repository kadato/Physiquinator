using System.Security.Claims;
using System.Text.Json;

namespace Physiquinator.Web.Services;

/// <summary>
/// Receives the browser's IndexedDB copies of the SQLite databases before the Blazor
/// circuit starts, so a freshly restarted dyno opens with the visitor's data intact.
/// </summary>
public static class WebDbRestoreEndpoint
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Flipped once the first interactive Blazor circuit has started in this process. From that
    /// moment the on-disk databases are open (or were opened) by pooled SQLite
    /// connections, and the server's copy is newer than or equal to anything the
    /// browser could push. Restoring past this point replaces the file out from
    /// under those pooled handles and silently orphans every later write, so the
    /// endpoint declines instead. A fresh process resets the flag, which is the
    /// one case the restore exists for: a freshly restarted dyno.
    /// </summary>
    public static bool CircuitsHaveStarted { get; private set; }

    public static void MarkCircuitsStarted() => CircuitsHaveStarted = true;

    public static IEndpointConventionBuilder MapPhysiquinatorBrowserDbRestore(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/api/db/restore")
    {
        // Cheap check the page runs before building and uploading a base64 copy
        // of every database. On a warm process the POST is declined anyway, so
        // the browser should not send the bytes at all.
        endpoints.MapGet(pattern + "/status", () =>
            Results.Ok(new { accept = !CircuitsHaveStarted }));

        return endpoints.MapPost(pattern, async (HttpContext context) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();

            var tenantKey = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrWhiteSpace(tenantKey))
                return Results.Unauthorized();

            if (CircuitsHaveStarted)
                return Results.Ok(new { restored = 0 });

            BrowserDbRestoreRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<BrowserDbRestoreRequest>(
                    context.Request.Body, JsonOptions, context.RequestAborted);
            }
            catch (JsonException)
            {
                return Results.BadRequest("Malformed request body.");
            }

            if (request?.Files is null)
                return Results.BadRequest("Missing files payload.");

            var directory = WebDatabasePathProvider.ResolveDatabaseDirectory();
            var restored = 0;
            var failed = new List<string>();

            foreach (BrowserDbFile file in request.Files)
            {
                if (string.IsNullOrEmpty(file.Name) || string.IsNullOrEmpty(file.Data))
                    continue;

                var name = Path.GetFileName(file.Name);
                if (!IsAllowedDatabaseName(name, tenantKey))
                    continue;

                try
                {
                    var bytes = Convert.FromBase64String(file.Data);
                    var finalPath = Path.Combine(directory, name);
                    var stagingPath = finalPath + ".restoring";
                    await File.WriteAllBytesAsync(stagingPath, bytes, context.RequestAborted);
                    File.Move(stagingPath, finalPath, overwrite: true);

                    // The old WAL may reference frames from a different database file. Discard it.
                    foreach (var sidecar in new[] { finalPath + "-wal", finalPath + "-shm" }.Where(File.Exists))
                    {
                        File.Delete(sidecar);
                    }

                    restored++;
                }
                catch (FormatException)
                {
                    // Invalid base64 in one file. Keep restoring the others.
                    failed.Add(name);
                }
                catch (IOException)
                {
                    // Another circuit may hold the file open. It will retry on the next page load.
                    failed.Add(name);
                }
                catch (UnauthorizedAccessException)
                {
                    // File is locked by SQLite (WAL) or by AV. Same retry semantics as IOException.
                    failed.Add(name);
                }
            }

            if (failed.Count > 0 && restored == 0)
                return Results.Problem("Could not write database files: " + string.Join(", ", failed), statusCode: 500);

            return Results.Ok(new { restored, failed });
        })
        .RequireRateLimiting("restore");
    }

    private static bool IsAllowedDatabaseName(string name, string tenantKey)
    {
        var prefix = $"physiquinator_{tenantKey}";
        const string suffix = ".db3";
        if (name.Length < prefix.Length + suffix.Length ||
            !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var profilePart = name[prefix.Length..(name.Length - suffix.Length)];
        if (profilePart.Length == 0)
            return true;

        return profilePart.Length == 37
            && profilePart[0] == '_'
            && Guid.TryParse(profilePart[1..], out _);
    }

    private sealed record BrowserDbFile(string Name, string Data);

    private sealed record BrowserDbRestoreRequest(IReadOnlyList<BrowserDbFile>? Files);
}
