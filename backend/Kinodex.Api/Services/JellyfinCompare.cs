using System.Globalization;
using System.Text;

namespace Kinodex.Api.Services;

// Matches Kinodex titles with Jellyfin's (docs/design/jellyfin-compare.md): by TMDB id first, then
// by title and year for anything left. No I/O, so it's tested on its own.
public static class JellyfinCompare
{
    // IsStreaming and JellyfinItemId: as saved, so the page can show what Update Streaming would change
    public record KinodexTitle(int Id, string Title, int Year, int? TmdbId, bool IsStreaming = false, string? JellyfinItemId = null);
    public record JellyfinTitle(string Id, string Title, int Year, int? TmdbId);

    // MatchedBy: "tmdb" (the same TMDB id) or "title" (the same title and year)
    public record TitleMatch(KinodexTitle Kinodex, JellyfinTitle Jellyfin, string MatchedBy);

    // A title marked "Don't own" (Models/NotOwnedTitle.cs)
    public record NotOwnedMark(string Title, int Year, int? TmdbId);

    // NotOwned: on Jellyfin, not in Kinodex, and marked "Don't own", so not in OnlyOnJellyfin.
    // JellyfinCount and KinodexCount: how many titles each side has (Jellyfin's every copy), to
    // check against the server's own counts
    public record LibraryComparison(
        List<JellyfinTitle> OnlyOnJellyfin,
        List<JellyfinTitle> NotOwned,
        List<KinodexTitle> OnlyInKinodex,
        List<TitleMatch> InBoth,
        int JellyfinCount,
        int KinodexCount);

    public static LibraryComparison Compare(
        IReadOnlyList<KinodexTitle> kinodex,
        IReadOnlyList<JellyfinTitle> jellyfin,
        IReadOnlyList<NotOwnedMark>? notOwnedMarks = null)
    {
        var byTmdbId = jellyfin.Where(j => j.TmdbId is not null).ToLookup(j => j.TmdbId!.Value);
        var byTitle = jellyfin.ToLookup(j => TitleKey(j.Title));

        var inBoth = new List<TitleMatch>();
        var onlyInKinodex = new List<KinodexTitle>();

        foreach (var title in kinodex)
        {
            var match = title.TmdbId is int tmdbId ? byTmdbId[tmdbId].FirstOrDefault() : null;
            var matchedBy = "tmdb";
            if (match is null)
            {
                match = byTitle[TitleKey(title.Title)].FirstOrDefault(j => SameYear(title.Year, j.Year) && !DifferentTmdbIds(title, j));
                matchedBy = "title";
            }

            if (match is null)
            {
                onlyInKinodex.Add(title);
            }
            else
            {
                // Two copies of a movie in Kinodex (say, two editions) both match the one file
                inBoth.Add(new TitleMatch(title, match, matchedBy));
            }
        }

        // The other way round, by the same rules: a Jellyfin item is in Kinodex if any Kinodex title
        // matches it. Every copy counts, not just the one a Kinodex title happened to pair with, since
        // a server can hold a film more than once (a 4K and an HD library, alternate versions).
        var kinodexByTmdbId = kinodex.Where(k => k.TmdbId is not null).ToLookup(k => k.TmdbId!.Value);
        var kinodexByTitle = kinodex.ToLookup(k => TitleKey(k.Title));
        bool InKinodex(JellyfinTitle j) =>
            (j.TmdbId is int tmdbId && kinodexByTmdbId[tmdbId].Any()) ||
            kinodexByTitle[TitleKey(j.Title)].Any(k => SameYear(k.Year, j.Year) && !DifferentTmdbIds(k, j));

        // A film missing from Kinodex is listed once, however many copies the server has
        // (or marked "Don't own", in that list instead)
        var marks = notOwnedMarks ?? [];
        var marksByTmdbId = marks.Where(m => m.TmdbId is not null).ToLookup(m => m.TmdbId!.Value);
        var marksByTitle = marks.ToLookup(m => TitleKey(m.Title));
        var missing = jellyfin
            .Where(j => !InKinodex(j))
            .DistinctBy(j => j.TmdbId?.ToString() ?? $"{TitleKey(j.Title)}|{j.Year}")
            .OrderBy(j => SortKey(j.Title), StringComparer.InvariantCultureIgnoreCase).ThenBy(j => j.Year)
            .ToLookup(j =>
                (j.TmdbId is int tmdbId && marksByTmdbId[tmdbId].Any()) ||
                marksByTitle[TitleKey(j.Title)].Any(m => IsMarkFor(m, j.Title, j.Year, j.TmdbId)));

        return new LibraryComparison(
            missing[false].ToList(),
            missing[true].ToList(),
            onlyInKinodex.OrderBy(k => SortKey(k.Title), StringComparer.InvariantCultureIgnoreCase).ThenBy(k => k.Year).ToList(),
            inBoth.OrderBy(m => SortKey(m.Kinodex.Title), StringComparer.InvariantCultureIgnoreCase).ThenBy(m => m.Kinodex.Year).ToList(),
            jellyfin.Count,
            kinodex.Count);
    }

    // Whether a "Don't own" mark is for this title: the same TMDB id, or (when either has none) the
    // same title and year. Stricter about years than the comparison, as both come from Jellyfin, and
    // a mark that no longer fits only puts the title back in the list, where one that fits too
    // easily would hide another film.
    public static bool IsMarkFor(NotOwnedMark mark, string title, int year, int? tmdbId) =>
        mark.TmdbId is not null && tmdbId is not null
            ? mark.TmdbId == tmdbId
            : mark.Year == year && TitleKey(mark.Title) == TitleKey(title);

    // Release years can differ by one between sources (a festival premiere, a time zone), and an
    // unknown year (0) matches any
    private static bool SameYear(int a, int b) => a == 0 || b == 0 || Math.Abs(a - b) <= 1;

    // Both have TMDB ids and they differ: different films, however alike their titles
    private static bool DifferentTmdbIds(KinodexTitle k, JellyfinTitle j) =>
        k.TmdbId is not null && j.TmdbId is not null && k.TmdbId != j.TmdbId;

    private static string SortKey(string title) => LibraryTitle.WithoutArticle(title);

    // A title reduced to what matters for matching: no leading article, accents, case or
    // punctuation ("The Lord of the Rings: The Fellowship..." and "Lord of the Rings - The
    // Fellowship..." meet)
    internal static string TitleKey(string title)
    {
        var decomposed = LibraryTitle.WithoutArticle(title).Normalize(NormalizationForm.FormD);
        var key = new StringBuilder(decomposed.Length);
        var lastWasSpace = true;
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (c is '\'' or '’') continue; // "Schindler's" and "Schindlers" meet
            if (char.IsLetterOrDigit(c))
            {
                key.Append(char.ToLowerInvariant(c));
                lastWasSpace = false;
            }
            else if (!lastWasSpace && (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c)))
            {
                key.Append(' ');
                lastWasSpace = true;
            }
        }
        return key.ToString().TrimEnd();
    }
}
