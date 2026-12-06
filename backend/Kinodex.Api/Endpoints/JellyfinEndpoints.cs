using System.Security.Claims;
using System.Security.Cryptography;
using Kinodex.Api.Data;
using Kinodex.Api.Models;
using Kinodex.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using static Kinodex.Api.Services.JellyfinCompare;

namespace Kinodex.Api.Endpoints;

// The user's Jellyfin connection and the library comparison (docs/design/jellyfin-compare.md)
public static class JellyfinEndpoints
{
    // What the browser sees of a connection: never the key
    public record JellyfinStatus(
        bool Connected,
        string? ServerUrl,
        string? ServerName,
        string? ServerVersion,
        DateTime? ConnectedAt);

    public record JellyfinConnectRequest(string ServerUrl, string ApiKey);

    public record JellyfinComparison(LibraryComparison Movies, LibraryComparison Shows, DateTime ComparedAt);

    // One of the server's libraries, and whether it's compared. Type is Jellyfin's content type
    // ("movies", "tvshows", "homevideos", "musicvideos", or "" for mixed).
    public record JellyfinLibrary(string Id, string Name, string Type, bool Selected);

    public record JellyfinLibrarySelection(List<string> LibraryIds);

    // Update Streaming: for each title, the Jellyfin item it's on (Streaming on, linked) or null
    // (not on Jellyfin: Streaming off, unlinked). Titles left out are left as they are.
    public record StreamingChange(int Id, string? JellyfinItemId);
    public record JellyfinStreamingUpdate(List<StreamingChange> Movies, List<StreamingChange> Shows);
    public record JellyfinStreamingResult(int TurnedOn, int TurnedOff);

    // Linking a title just added: the Jellyfin item it was linked to, or null when it isn't on Jellyfin
    public record JellyfinLinkResult(string? JellyfinItemId);

    // Titles on Jellyfin to mark "Don't own", or unmark. Kind: "movie" or "show" (TitleKinds).
    public record NotOwnedRequest(string Kind, List<NotOwnedMark> Titles, bool NotOwned);

    private const string KeyPurpose = "Kinodex.Jellyfin.ApiKey";

    public static void MapJellyfinEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/jellyfin").RequireAuthorization();

        // GET the connection, if any
        group.MapGet("/", async (ClaimsPrincipal user, MovieDbContext db) =>
        {
            var connection = await db.JellyfinConnections.FindAsync(UserId(user));
            return Results.Ok(StatusOf(connection));
        }).Produces<JellyfinStatus>();

        // PUT connect: checks the address and key against the server, then saves them
        group.MapPut("/", async (
            JellyfinConnectRequest request,
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection,
            DataProtectionSecret secret,
            IHostEnvironment environment,
            IConfiguration configuration) =>
        {
            // Keys are only saved once the key ring is locked with a secret outside the database
            // (local development excepted)
            if (!secret.IsSet && !environment.IsDevelopment())
                return Results.Json(
                    new { error = $"Jellyfin connections aren't set up on this server ({DataProtectionSecret.SettingName}, {DataProtectionSecret.MinimumLength}+ characters)." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            if (!TryNormalizeUrl(request.ServerUrl, PublicAddress.AllowsPrivate(environment, configuration), out var serverUrl, out var urlError))
                return Results.BadRequest(new { error = urlError });
            var apiKey = request.ApiKey.Trim();
            if (apiKey.Length == 0)
                return Results.BadRequest(new { error = "Enter an API key from Jellyfin (Dashboard → API Keys)." });

            JellyfinClient.ServerInfo info;
            try
            {
                info = await jellyfin.GetServerInfoAsync(serverUrl, apiKey);
            }
            catch (JellyfinClient.JellyfinException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var userId = UserId(user);
            var connection = await db.JellyfinConnections.FindAsync(userId);
            if (connection is null)
            {
                connection = new JellyfinConnection { UserId = userId };
                db.JellyfinConnections.Add(connection);
            }
            // A different server has different libraries and items, so the choice of libraries
            // starts over and the titles' Play links (to the old server's items) are forgotten
            if (connection.ServerUrl != serverUrl)
            {
                connection.LibraryIds = [];
                await ForgetLinksAsync(db, userId);
            }
            connection.ServerUrl = serverUrl;
            connection.ProtectedApiKey = protection.CreateProtector(KeyPurpose).Protect(apiKey);
            connection.ServerName = info.Name;
            connection.ServerVersion = info.Version;
            connection.ConnectedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();

            return Results.Ok(StatusOf(connection));
        }).Produces<JellyfinStatus>();

        // DELETE disconnect: forgets the address and key, and the titles' Play links (Streaming
        // itself is left as it is)
        group.MapDelete("/", async (ClaimsPrincipal user, MovieDbContext db) =>
        {
            var userId = UserId(user);
            var connection = await db.JellyfinConnections.FindAsync(userId);
            if (connection is not null)
            {
                db.JellyfinConnections.Remove(connection);
                await db.SaveChangesAsync();
                await ForgetLinksAsync(db, userId);
            }
            return Results.NoContent();
        });

        // GET the server's libraries that can hold movies or series, and which are compared
        group.MapGet("/libraries", async (
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection) =>
        {
            var (connection, apiKey, problem) = await OpenAsync(UserId(user), db, protection);
            if (problem is not null) return problem;

            try
            {
                var libraries = await jellyfin.GetLibrariesAsync(connection!.ServerUrl, apiKey!);
                return Results.Ok(Describe(libraries, connection.LibraryIds));
            }
            catch (JellyfinClient.JellyfinException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }
        }).Produces<List<JellyfinLibrary>>();

        // PUT which libraries to compare (at least one)
        group.MapPut("/libraries", async (
            JellyfinLibrarySelection selection,
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection) =>
        {
            var (connection, apiKey, problem) = await OpenAsync(UserId(user), db, protection);
            if (problem is not null) return problem;

            List<JellyfinClient.Library> libraries;
            try
            {
                libraries = await jellyfin.GetLibrariesAsync(connection!.ServerUrl, apiKey!);
            }
            catch (JellyfinClient.JellyfinException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }

            // Only the server's own libraries, in its order
            var chosen = libraries.Select(l => l.Id).Where(selection.LibraryIds.Contains).ToList();
            if (chosen.Count == 0)
                return Results.BadRequest(new { error = "Choose at least one library to compare." });

            // Every library chosen is the same as none chosen: all of them, new ones included
            connection.LibraryIds = chosen.Count == libraries.Count ? [] : chosen;
            await db.SaveChangesAsync();
            return Results.Ok(Describe(libraries, connection.LibraryIds));
        }).Produces<List<JellyfinLibrary>>();

        // GET compare: the Jellyfin libraries against the user's movies and TV shows
        group.MapGet("/compare", async (
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection) =>
        {
            var userId = UserId(user);
            var (connection, apiKey, problem) = await OpenAsync(userId, db, protection);
            if (problem is not null) return problem;

            List<JellyfinClient.LibraryItem> items;
            try
            {
                items = await ReadChosenLibrariesAsync(jellyfin, connection!, apiKey!,
                    libraryId => jellyfin.GetLibraryAsync(connection!.ServerUrl, apiKey!, libraryId));
            }
            catch (JellyfinClient.JellyfinException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
            }

            var movies = await db.Movies
                .Where(m => m.UserId == userId)
                .Select(m => new KinodexTitle(m.Id, m.Title, m.Year, m.TmdbId, m.IsStreaming, m.JellyfinItemId))
                .ToListAsync();
            var shows = await db.TvShows
                .Where(s => s.UserId == userId)
                .Select(s => new KinodexTitle(s.Id, s.Title, s.Year, s.TmdbId, s.IsStreaming, s.JellyfinItemId))
                .ToListAsync();

            var marks = (await db.NotOwnedTitles.Where(t => t.UserId == userId).ToListAsync())
                .ToLookup(t => t.Kind, t => new NotOwnedMark(t.Title, t.Year, t.TmdbId));

            return Results.Ok(new JellyfinComparison(
                Compare(movies, TitlesOfType(items, "Movie"), marks[TitleKinds.Movie].ToList()),
                Compare(shows, TitlesOfType(items, "Series"), marks[TitleKinds.Show].ToList()),
                DateTime.UtcNow));
        }).Produces<JellyfinComparison>();

        // PUT mark titles on Jellyfin "Don't own" (not discs of the user's, so not missing from
        // Kinodex), or unmark them. The marks are about what the user owns, not the server, so
        // disconnecting or changing server keeps them.
        group.MapPut("/not-owned", async (NotOwnedRequest request, ClaimsPrincipal user, MovieDbContext db) =>
        {
            if (!TitleKinds.IsKnown(request.Kind))
                return Results.BadRequest(new { error = "Kind must be movie or show." });
            if (request.Titles is not { Count: > 0 } || request.Titles.Any(t => string.IsNullOrWhiteSpace(t?.Title)))
                return Results.BadRequest(new { error = "Choose the titles to mark." });

            var userId = UserId(user);
            var saved = await db.NotOwnedTitles.Where(t => t.UserId == userId && t.Kind == request.Kind).ToListAsync();
            foreach (var title in request.Titles)
            {
                var existing = saved
                    .Where(t => IsMarkFor(new NotOwnedMark(t.Title, t.Year, t.TmdbId), title.Title, title.Year, title.TmdbId))
                    .ToList();
                if (!request.NotOwned)
                {
                    db.NotOwnedTitles.RemoveRange(existing);
                }
                else if (existing.Count == 0)
                {
                    var mark = new NotOwnedTitle { UserId = userId, Kind = request.Kind, Title = title.Title, Year = title.Year, TmdbId = title.TmdbId };
                    db.NotOwnedTitles.Add(mark);
                    saved.Add(mark);
                }
            }
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        // POST link a title just added: finds it on Jellyfin (in the compared libraries) and, when
        // it's there, links it and turns Streaming on, as Update Streaming would. When it isn't,
        // nothing changes: Streaming is never turned off here (it may be streamed from somewhere
        // else). The page calls this after adding, without waiting for it.
        group.MapPost("/movies/{id:int}/link", async (
            int id,
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection) =>
        {
            var userId = UserId(user);
            var movie = await db.Movies.FirstOrDefaultAsync(m => m.Id == id && m.UserId == userId);
            if (movie is null) return Results.NotFound();
            return await LinkAsync(new KinodexTitle(movie.Id, movie.Title, movie.Year, movie.TmdbId), "Movie", itemId =>
            {
                movie.JellyfinItemId = itemId;
                movie.IsStreaming = true;
            }, userId, db, jellyfin, protection);
        }).Produces<JellyfinLinkResult>();

        group.MapPost("/shows/{id:int}/link", async (
            int id,
            ClaimsPrincipal user,
            MovieDbContext db,
            JellyfinClient jellyfin,
            IDataProtectionProvider protection) =>
        {
            var userId = UserId(user);
            var show = await db.TvShows.FirstOrDefaultAsync(s => s.Id == id && s.UserId == userId);
            if (show is null) return Results.NotFound();
            return await LinkAsync(new KinodexTitle(show.Id, show.Title, show.Year, show.TmdbId), "Series", itemId =>
            {
                show.JellyfinItemId = itemId;
                show.IsStreaming = true;
            }, userId, db, jellyfin, protection);
        }).Produces<JellyfinLinkResult>();

        // POST Update Streaming: the changes the user confirmed on the page, worked out there from
        // the comparison. Only the user's own titles change; unknown ids are ignored.
        group.MapPost("/streaming", async (JellyfinStreamingUpdate update, ClaimsPrincipal user, MovieDbContext db) =>
        {
            var userId = UserId(user);
            if (await db.JellyfinConnections.FindAsync(userId) is null)
                return Results.Conflict(new { error = "Connect a Jellyfin server first." });
            if (update.Movies.Concat(update.Shows).Any(c => c.JellyfinItemId is { } id && !IsItemId(id)))
                return Results.BadRequest(new { error = "That isn't a Jellyfin item id." });

            var movieChanges = update.Movies.DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.JellyfinItemId);
            var showChanges = update.Shows.DistinctBy(c => c.Id).ToDictionary(c => c.Id, c => c.JellyfinItemId);
            var movies = await db.Movies.Where(m => m.UserId == userId && movieChanges.Keys.Contains(m.Id)).ToListAsync();
            var shows = await db.TvShows.Where(s => s.UserId == userId && showChanges.Keys.Contains(s.Id)).ToListAsync();

            int turnedOn = 0, turnedOff = 0;
            void Count(bool was, bool now)
            {
                if (now && !was) turnedOn++;
                else if (!now && was) turnedOff++;
            }
            foreach (var movie in movies)
            {
                var itemId = movieChanges[movie.Id];
                Count(movie.IsStreaming, itemId is not null);
                movie.IsStreaming = itemId is not null;
                movie.JellyfinItemId = itemId;
            }
            foreach (var show in shows)
            {
                var itemId = showChanges[show.Id];
                Count(show.IsStreaming, itemId is not null);
                show.IsStreaming = itemId is not null;
                show.JellyfinItemId = itemId;
            }
            await db.SaveChangesAsync();

            return Results.Ok(new JellyfinStreamingResult(turnedOn, turnedOff));
        }).Produces<JellyfinStreamingResult>();
    }

    // Jellyfin's item ids are GUIDs (32 hex digits, or with dashes); they go into a link to the
    // server, so nothing else is taken
    private static bool IsItemId(string id) => Guid.TryParseExact(id, "N", out _) || Guid.TryParseExact(id, "D", out _);

    // Looks for one title on Jellyfin, by the comparison's rules, among the items that could be it
    // (JellyfinClient.FindCandidatesAsync), and links it when found (link saves the item id)
    private static async Task<IResult> LinkAsync(
        KinodexTitle title,
        string type,
        Action<string> link,
        string userId,
        MovieDbContext db,
        JellyfinClient jellyfin,
        IDataProtectionProvider protection)
    {
        var (connection, apiKey, problem) = await OpenAsync(userId, db, protection);
        if (problem is not null) return problem;

        List<JellyfinClient.LibraryItem> candidates;
        try
        {
            candidates = await ReadChosenLibrariesAsync(jellyfin, connection!, apiKey!,
                libraryId => jellyfin.FindCandidatesAsync(connection!.ServerUrl, apiKey!, title.Title, title.Year, libraryId));
        }
        catch (JellyfinClient.JellyfinException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
        }

        var match = Compare([title], TitlesOfType(candidates, type)).InBoth.FirstOrDefault();
        if (match is null || !IsItemId(match.Jellyfin.Id))
            return Results.Ok(new JellyfinLinkResult(null));

        link(match.Jellyfin.Id);
        await db.SaveChangesAsync();
        return Results.Ok(new JellyfinLinkResult(match.Jellyfin.Id));
    }

    private static JellyfinTitle[] TitlesOfType(List<JellyfinClient.LibraryItem> items, string type) => items
        .Where(i => i.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
        .Select(i => new JellyfinTitle(i.Id, i.Title, i.Year, i.TmdbId))
        .ToArray();

    // Removes every Jellyfin link: they point at items on a server that's no longer the connected one
    private static async Task ForgetLinksAsync(MovieDbContext db, string userId)
    {
        // Movies and shows alike (one Titles table)
        await db.Titles.Where(t => t.UserId == userId && t.JellyfinItemId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.JellyfinItemId, (string?)null));
    }

    // The user's connection and its key, or the response to send when there's no usable one
    private static async Task<(JellyfinConnection? Connection, string? ApiKey, IResult? Problem)> OpenAsync(
        string userId, MovieDbContext db, IDataProtectionProvider protection)
    {
        var connection = await db.JellyfinConnections.FindAsync(userId);
        if (connection is null)
            return (null, null, Results.Conflict(new { error = "Connect a Jellyfin server first." }));
        try
        {
            return (connection, protection.CreateProtector(KeyPurpose).Unprotect(connection.ProtectedApiKey), null);
        }
        catch (CryptographicException)
        {
            return (null, null, Results.Conflict(new { error = "The saved API key can't be read any more. Connect again." }));
        }
    }

    // Reads (read: given a library id, or null for every library) across every library, or only the
    // chosen ones (those still on the server)
    private static async Task<List<JellyfinClient.LibraryItem>> ReadChosenLibrariesAsync(
        JellyfinClient jellyfin, JellyfinConnection connection, string apiKey,
        Func<string?, Task<List<JellyfinClient.LibraryItem>>> read)
    {
        if (connection.LibraryIds.Count == 0)
            return await read(null);

        var onServer = (await jellyfin.GetLibrariesAsync(connection.ServerUrl, apiKey)).Select(l => l.Id).ToHashSet();
        var items = new List<JellyfinClient.LibraryItem>();
        foreach (var libraryId in connection.LibraryIds.Where(onServer.Contains))
            items.AddRange(await read(libraryId));
        return items.DistinctBy(i => i.Id).ToList();
    }

    private static List<JellyfinLibrary> Describe(List<JellyfinClient.Library> libraries, List<string> chosen) =>
        libraries.Select(l => new JellyfinLibrary(l.Id, l.Name, l.Type, chosen.Count == 0 || chosen.Contains(l.Id))).ToList();

    private static string UserId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Signed in without a user id.");

    private static JellyfinStatus StatusOf(JellyfinConnection? connection) => connection is null
        ? new JellyfinStatus(false, null, null, null, null)
        : new JellyfinStatus(true, connection.ServerUrl, connection.ServerName, connection.ServerVersion, connection.ConnectedAt);

    // The server's base address, e.g. "https://jellyfin.example.com" or ".../jellyfin" behind a
    // reverse proxy. https only, so the key isn't sent in the clear, except in local development
    // or self-hosted with Jellyfin:AllowPrivateAddresses on (a Jellyfin on the home network). A bare host name gets https:// added.
    internal static bool TryNormalizeUrl(string? input, bool allowHttp, out string url, out string error)
    {
        url = "";
        error = "Enter the server's address, e.g. https://jellyfin.example.com.";
        var text = input?.Trim() ?? "";
        if (text.Length == 0) return false;
        if (!text.Contains("://")) text = "https://" + text;

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
            return false;

        if (uri.Scheme == "http" && !allowHttp)
        {
            error = "Use the server's https address, so the API key isn't sent in the clear.";
            return false;
        }

        url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }
}
