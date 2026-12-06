import { describe, expect, it } from "vitest";
import type { JellyfinComparison, JellyfinTitle, LibraryComparison } from "../../types";
import { withNotOwned } from "./notOwned";

const title = (id: string, name: string): JellyfinTitle => ({ id, title: name, year: 2000, tmdbId: null });
const library = (onlyOnJellyfin: JellyfinTitle[]): LibraryComparison => ({
  onlyOnJellyfin,
  notOwned: [],
  onlyInKinodex: [],
  inBoth: [],
  jellyfinCount: onlyOnJellyfin.length,
  kinodexCount: 0,
});

describe("Don't own", () => {
  const alien = title("a", "Alien");
  const heat = title("h", "Heat");
  const thing = title("t", "The Thing");
  const before: JellyfinComparison = {
    movies: library([alien, heat, thing]),
    shows: library([title("a", "Lost")]),
    comparedAt: "2026-12-06T00:00:00Z",
  };

  it("moves the marked titles to their own list, in title order, leaving the other kind alone", () => {
    const after = withNotOwned(before, { kind: "movie", titles: [thing, alien], notOwned: true });
    expect(after.movies.onlyOnJellyfin).toEqual([heat]);
    expect(after.movies.notOwned).toEqual([alien, thing]);
    expect(after.shows).toEqual(before.shows);
  });

  it("puts them back where they were when undone", () => {
    const marked = withNotOwned(before, { kind: "movie", titles: [alien, heat], notOwned: true });
    expect(withNotOwned(marked, { kind: "movie", titles: [alien, heat], notOwned: false })).toEqual(before);
  });
});
