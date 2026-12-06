import { useState } from "react";
import { ExternalLink } from "lucide-react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import type { JellyfinTitle } from "../../types";
import { useMarkNotOwned } from "./api";
import type { TitleKind } from "./streaming";
import { jellyfinItemUrl } from "./urls";

// Titles on Jellyfin that aren't in Kinodex, to mark "Don't own" or (the marked ones) put back: one
// at a time with the row's button, or several ticked with the one at the top
function JellyfinTitleList({
  titles,
  kind,
  serverUrl,
  marked,
}: {
  titles: JellyfinTitle[];
  kind: TitleKind;
  serverUrl: string;
  marked: boolean; // The "Don't own" list, whose button is Undo
}) {
  const save = useMarkNotOwned();
  const [ticked, setTicked] = useState<ReadonlySet<string>>(new Set());
  const chosen = titles.filter((t) => ticked.has(t.id));
  const all = chosen.length === titles.length;
  const action = marked ? "Undo" : "Don't own";

  const tick = (changed: JellyfinTitle[], on: boolean) =>
    setTicked((current) => {
      const next = new Set(current);
      for (const { id } of changed) {
        if (on) next.add(id);
        else next.delete(id);
      }
      return next;
    });

  const apply = (changed: JellyfinTitle[]) =>
    save.mutate(
      { kind, titles: changed, notOwned: !marked },
      {
        onSuccess: () => tick(changed, false),
        onError: (error) => toast.error(error.message),
      },
    );

  return (
    <>
      {/* Always there, so ticking a title moves nothing */}
      <div className="flex items-center justify-between gap-2 border-b border-border py-1.5 pr-1 pl-3">
        <label className="flex cursor-pointer items-center gap-2.5 py-1 text-sm text-muted-foreground tabular-nums">
          <Checkbox checked={all} onCheckedChange={() => tick(titles, !all)} />
          {chosen.length > 0 ? `${chosen.length.toLocaleString()} selected` : "Select all"}
        </label>
        <Button variant="outline" size="sm" disabled={chosen.length === 0 || save.isPending} onClick={() => apply(chosen)}>
          {action}
        </Button>
      </div>
      <ul className="p-1">
        {titles.map((title) => (
          <li key={title.id} className="flex items-center gap-1 rounded-md pl-2 text-sm hover:bg-accent">
            <label className="flex min-w-0 flex-1 cursor-pointer items-center gap-2.5 py-1.5">
              <Checkbox checked={ticked.has(title.id)} onCheckedChange={(on) => tick([title], on === true)} />
              <span className="min-w-0 truncate">{title.title}</span>
              {title.year > 0 && <span className="shrink-0 text-muted-foreground tabular-nums">{title.year}</span>}
            </label>
            <Button
              variant="ghost"
              size="sm"
              className="px-2 font-normal text-muted-foreground"
              aria-label={`${action}: ${title.title}`}
              disabled={save.isPending}
              onClick={() => apply([title])}
            >
              {action}
            </Button>
            <Button asChild variant="ghost" size="icon-sm" className="text-muted-foreground">
              <a
                href={jellyfinItemUrl(serverUrl, title.id)}
                target="_blank"
                rel="noreferrer"
                title="Open in Jellyfin"
                aria-label={`Open ${title.title} in Jellyfin`}
              >
                <ExternalLink className="size-3.5" />
              </a>
            </Button>
          </li>
        ))}
      </ul>
    </>
  );
}

export default JellyfinTitleList;
