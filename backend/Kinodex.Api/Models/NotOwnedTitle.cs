namespace Kinodex.Api.Models;

// A title on the user's Jellyfin that they've marked "Don't own" (say, a borrowed disc, scanned and
// given back), so the comparison doesn't list it as missing from Kinodex. Not part of the library.
// Kept by what the title is rather than its Jellyfin item, whose id changes when a file is replaced
// and differs between copies (docs/design/jellyfin-compare.md).
public class NotOwnedTitle
{
    public int Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string Kind { get; set; } = TitleKinds.Movie; // TitleKinds
    public int? TmdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public int Year { get; set; } // 0 when unknown
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
