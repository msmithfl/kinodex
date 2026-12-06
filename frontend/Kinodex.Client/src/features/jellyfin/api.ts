import { useCallback } from "react";
import { useMutation, useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useApi } from "../../utils/api";
import type {
  JellyfinComparison,
  JellyfinLibrary,
  JellyfinLinkResult,
  JellyfinStatus,
  JellyfinStreamingResult,
  JellyfinStreamingUpdate,
  NotOwnedRequest,
} from "../../types";
import { movieKeys } from "../movies/api";
import { tvShowKeys } from "../tvShows/api";
import { withNotOwned, type NotOwnedChange } from "./notOwned";
import { withUpdate } from "./streaming";

// Movies and shows carry their Jellyfin items (the drawer's Jellyfin link), which connecting to another server,
// disconnecting and Update Streaming all change
const refreshTitles = (queryClient: QueryClient) => {
  queryClient.invalidateQueries({ queryKey: movieKeys.all });
  queryClient.invalidateQueries({ queryKey: tvShowKeys.all });
};

// The Jellyfin connection and comparison (docs/design/jellyfin-compare.md)
export const jellyfinKeys = {
  status: ["jellyfin", "status"] as const,
  compare: ["jellyfin", "compare"] as const,
  libraries: ["jellyfin", "libraries"] as const,
};

// Whether a server is connected, and which
export function useJellyfinStatus(enabled = true) {
  const api = useApi();
  return useQuery({
    queryKey: jellyfinKeys.status,
    queryFn: () => api.get<JellyfinStatus>("/jellyfin"),
    enabled,
  });
}

// For after a title is added: looks for it on Jellyfin and, when it's there, links it (Streaming
// on, the Jellyfin logo in its drawer). Not awaited by the add: the lists refresh once it's linked.
// Only with a server connected; a failure just leaves it unlinked (Update Streaming can link it).
export function useLinkToJellyfin() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useCallback(
    async (kind: "movie" | "show", id: number) => {
      try {
        const status = await queryClient.ensureQueryData({
          queryKey: jellyfinKeys.status,
          queryFn: () => api.get<JellyfinStatus>("/jellyfin"),
        });
        if (!status.connected) return;
        const path = kind === "movie" ? "movies" : "shows";
        const { jellyfinItemId } = await api.post<JellyfinLinkResult>(`/jellyfin/${path}/${id}/link`);
        if (jellyfinItemId) {
          queryClient.invalidateQueries({ queryKey: kind === "movie" ? movieKeys.all : tvShowKeys.all });
          // The comparison is out of date now too
          queryClient.invalidateQueries({ queryKey: jellyfinKeys.compare });
        }
      } catch (error) {
        console.warn("Couldn't look for the title on Jellyfin", error);
      }
    },
    [api, queryClient],
  );
}

// Checks the address and key against the server, then saves them
export function useConnectJellyfin() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (request: { serverUrl: string; apiKey: string }) => api.put<JellyfinStatus>("/jellyfin", request),
    onSuccess: (status) => {
      queryClient.setQueryData(jellyfinKeys.status, status);
      queryClient.removeQueries({ queryKey: jellyfinKeys.compare });
      queryClient.removeQueries({ queryKey: jellyfinKeys.libraries });
      refreshTitles(queryClient);
    },
  });
}

export function useDisconnectJellyfin() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: () => api.delete("/jellyfin"),
    onSuccess: () => {
      queryClient.setQueryData<JellyfinStatus>(jellyfinKeys.status, {
        connected: false,
        serverUrl: null,
        serverName: null,
        serverVersion: null,
        connectedAt: null,
      });
      queryClient.removeQueries({ queryKey: jellyfinKeys.compare });
      queryClient.removeQueries({ queryKey: jellyfinKeys.libraries });
      refreshTitles(queryClient);
    },
  });
}

// Saves the Streaming changes confirmed on the page (features/jellyfin/streaming.ts)
export function useUpdateStreaming() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (update: JellyfinStreamingUpdate) => api.post<JellyfinStreamingResult>("/jellyfin/streaming", update),
    onSuccess: (_result, update) => {
      queryClient.setQueryData<JellyfinComparison>(jellyfinKeys.compare, (comparison) =>
        comparison ? withUpdate(comparison, update) : comparison,
      );
      refreshTitles(queryClient);
    },
  });
}

// Marks titles on Jellyfin "Don't own", or unmarks them (features/jellyfin/notOwned.ts)
export function useMarkNotOwned() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ kind, titles, notOwned }: NotOwnedChange) => {
      const request: NotOwnedRequest = {
        kind,
        titles: titles.map(({ title, year, tmdbId }) => ({ title, year, tmdbId })),
        notOwned,
      };
      return api.put<void>("/jellyfin/not-owned", request);
    },
    onSuccess: (_result, change) => {
      queryClient.setQueryData<JellyfinComparison>(jellyfinKeys.compare, (comparison) =>
        comparison ? withNotOwned(comparison, change) : comparison,
      );
      // A comparison already on its way may have been made without this change: start it again
      if (queryClient.isFetching({ queryKey: jellyfinKeys.compare }) > 0)
        queryClient.invalidateQueries({ queryKey: jellyfinKeys.compare });
    },
  });
}

// The comparison, fetched fresh each time the page opens (Jellyfin's libraries change outside
// Kinodex), and only once a server is connected
export function useJellyfinComparison(connected: boolean) {
  const api = useApi();
  return useQuery({
    queryKey: jellyfinKeys.compare,
    queryFn: () => api.get<JellyfinComparison>("/jellyfin/compare"),
    enabled: connected,
    staleTime: 0,
    retry: false,
  });
}

// The server's libraries that can hold movies or series, and which are compared
export function useJellyfinLibraries(connected: boolean) {
  const api = useApi();
  return useQuery({
    queryKey: jellyfinKeys.libraries,
    queryFn: () => api.get<JellyfinLibrary[]>("/jellyfin/libraries"),
    enabled: connected,
    retry: false,
  });
}

// Saves which libraries to compare (at least one), then compares again
export function useSaveJellyfinLibraries() {
  const api = useApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (libraryIds: string[]) => api.put<JellyfinLibrary[]>("/jellyfin/libraries", { libraryIds }),
    onSuccess: (libraries) => {
      queryClient.setQueryData(jellyfinKeys.libraries, libraries);
      queryClient.invalidateQueries({ queryKey: jellyfinKeys.compare });
    },
  });
}
