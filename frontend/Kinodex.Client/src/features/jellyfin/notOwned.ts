import type { JellyfinComparison, JellyfinTitle, LibraryComparison } from "../../types";
import { compareTitles } from "../../utils/titleSort";
import type { TitleKind } from "./streaming";

// "Don't own" (docs/design/jellyfin-compare.md): titles on Jellyfin that aren't the user's discs, e.g.
// borrowed, scanned and given back. Marked, they move from "On Jellyfin, not in Kinodex" to a list
// of their own; unmarked, they move back.
export interface NotOwnedChange {
  kind: TitleKind;
  titles: JellyfinTitle[];
  notOwned: boolean;
}

const inOrder = (titles: JellyfinTitle[]) =>
  titles.sort((a, b) => compareTitles(a.title, b.title) || a.year - b.year);

// The comparison as it is once the change is saved, so the page needn't read Jellyfin again
export function withNotOwned(comparison: JellyfinComparison, { kind, titles, notOwned }: NotOwnedChange): JellyfinComparison {
  const ids = new Set(titles.map((t) => t.id));
  const move = (library: LibraryComparison): LibraryComparison => {
    const [from, to] = notOwned ? [library.onlyOnJellyfin, library.notOwned] : [library.notOwned, library.onlyOnJellyfin];
    const left = from.filter((t) => !ids.has(t.id));
    const joined = inOrder([...to, ...from.filter((t) => ids.has(t.id))]);
    return notOwned
      ? { ...library, onlyOnJellyfin: left, notOwned: joined }
      : { ...library, notOwned: left, onlyOnJellyfin: joined };
  };
  return kind === "movie"
    ? { ...comparison, movies: move(comparison.movies) }
    : { ...comparison, shows: move(comparison.shows) };
}
