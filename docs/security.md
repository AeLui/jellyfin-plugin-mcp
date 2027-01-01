# Security

## Model in one paragraph

The plugin lets a token holder act on Jellyfin as one specific user, restricted to the scopes granted to the token and, optionally, to some of that user's libraries. It never grants more than that user could do in Jellyfin itself, and the `admin` scope additionally requires the user to be an administrator. Anyone who holds a token holds that access, so treat tokens like passwords.

## Tokens

- Format: `jmcp_` followed by 32 random bytes in base64url (no padding).
- Storage: only the lowercase SHA-256 hash and an 8-character display prefix are stored in the plugin configuration. The plaintext is shown once, at creation. Tokens are never logged; tool-call logging (opt-in) records tool name, user, duration and outcome, never arguments or tokens.
- Tokens are looked up by hash on every request. Nothing about the principal is cached: revoking a token, disabling or deleting its user, or removing the user's administrator flag takes effect on the very next request.
- Optional expiry of 30 days, 90 days or 1 year, and an enabled flag.
- Jellyfin's generic plugin-configuration save (the endpoint that replaces the whole configuration object) cannot overwrite the token list: the plugin overrides `UpdateConfiguration` to keep the current tokens. A stale or hostile client therefore cannot resurrect revoked tokens or drop new ones. Tokens change only through the plugin's admin endpoints, under one lock.
- Token management endpoints (`/McpServer/Tokens`) require a Jellyfin administrator session (elevation policy). MCP tokens cannot manage tokens.

## Scopes

| Scope | Allows | Notes |
|---|---|---|
| `library` | Read-only browsing, search, details, history | Everything is limited to what the token's user may see. |
| `playback` | List sessions, play, control, send messages | The user's own sessions only (see below). |
| `manage` | Playlists, favorites, played state | The user's own watch state and favorites, plus playlists the user owns or may edit. |
| `admin` | Users, tasks, scans, metadata refresh, server status, all sessions, activity log | Granted only to administrators and dropped at request time if the user stops being one. |

Start with `library` and add scopes per client.

### Library access and parental controls

Library and parent ids are stricter: `libraryId` (search, recently added) must be one of the libraries `jellyfin_list_libraries` returns for the user, and `parentId` (browse) must be a visible folder that is not the server root. Jellyfin treats its root folders as visible to everyone, and using one as a query parent would bypass per-user library scoping and list hidden libraries, so they answer `Item not found`.

Every user-supplied item id (item, parent, library, series, person, playlist entries, play targets) is loaded with the user overload `ILibraryManager.GetItemById<BaseItem>(id, user)`. That overload enforces the user's enabled/blocked libraries and parental rating limits, so an item the user cannot see is indistinguishable from a missing one (`Item not found`).

`InternalItemsQuery` with `ItemIds` or `ParentId` is deliberately not used for this check: in Jellyfin 12.4 such a query does not enforce library-folder access, so a guessed id could leak an item from a hidden library. The one query that does set `ItemIds` loads the candidates of a text search (`VisibleItems.GetVisibleCandidates`): there the query is first scoped to the user's and the token's libraries, and the ids only narrow it further. Queries without those fields are scoped by Jellyfin to the user's libraries, and list results are always built from a user-scoped query.

Playlists and collections (box sets) are the exception to that scoping: the item query has no owner or share filter for playlists, and Jellyfin's own post-filter (`IsVisibleStandalone(user)`) is skipped when a query is run directly. Every list tool (`browse`, `search`, `recently_added`, `continue_watching`, `watch_history`, `get_person`) therefore runs through a shared helper that drops any playlist or collection the user cannot see (another user's private playlist, a collection outside the user's libraries) and keeps `totalCount` exact. `jellyfin_search` leaves playlists and collections out unless `types` asks for them. In a search without text, when `types` mixes them with other kinds the SQL paging is kept, so `totalCount` can slightly overcount by hidden items on later pages. By-id access (`get_item`, ...) already applies the same check inside `GetItemById<BaseItem>(id, user)`, and `jellyfin_list_playlists` uses `IPlaylistManager.GetPlaylists(userId)`, which filters by `IsVisible(user)`.

### Search providers

Text searches go through Jellyfin's search manager, like Jellyfin's own search. Search plugins the administrator installed therefore receive the search text, and an external one may send it to another service. Their results are only candidates: each one is filtered by the user's access and the token's libraries before it is returned. The plugin never logs the search text, but Jellyfin itself writes it to the server log when a provider fails (and at debug level).

### Library-restricted tokens

A token can be limited to some of its user's media libraries (the `LibraryIds` stored with the token; empty means every library the user can access, which is also how tokens created before this option load). The restriction only narrows the user's own access: an item must pass every check above and also belong to an allowed library.

- **Creation**: every id must be one of the user's media libraries, the children of the user root folder that the user can open (`GetUserRootFolder().GetChildren(user, true)`), excluding the collections and playlists folders. Anything else is a 400. The `admin` scope cannot be combined with a library list (400): the admin tools act on the whole server (all sessions, users, tasks, scans, activity log), so a limit could not hold for them.
- **At request time**: the allowed list is intersected again with the libraries the user can open now, so removing a library from the user also removes it from the token. A restricted token never gets the `admin` scope, even if one was stored by hand; it keeps its other scopes. Prompts follow the scopes (`library_health` disappears with `admin`) and only name tools, so they cannot bypass the restriction.
- **Membership**: an item belongs to the libraries `ILibraryManager.GetCollectionFolders(item)` returns, the same check Jellyfin uses for a user's enabled folders (`BaseItem.IsVisibleStandaloneInternal`). Lookups by id (`ItemLookup`) apply it after the user-aware `GetItemById<BaseItem>(id, user)`, so an item of another library answers `Item not found` exactly like a missing one.
- **Queries**: list queries without a parent get `InternalItemsQuery.TopParentIds` set to the allowed libraries' physical folder ids (what `LibraryManager.AddUserToQuery` would set for all of the user's libraries), plus the user's collections and playlists folders. Because a preset `TopParentIds` makes Jellyfin skip its own scoping, the plugin computes it from the user's own libraries only. Queries with a parent run only after the parent was checked. `totalCount` is exact: whenever items have to be checked one by one, the query is run unpaged and paged in memory.
- **Items outside libraries**: a playlist or collection is visible when it is empty or holds at least one entry of an allowed library, and only those entries are listed, counted, played, marked played or copied into another playlist. People, artists, genres and studios are visible only when an item of an allowed library refers to them (a one-row probe query), which also covers `jellyfin_search` with `types: ["music_artist"]`, where Jellyfin's own library filter exempts artists.
- **Per tool**: `jellyfin_list_libraries` returns the allowed libraries themselves rather than the user's views (a grouped view can merge hidden libraries). `jellyfin_next_up` walks only the allowed libraries. `jellyfin_similar_items` and `jellyfin_movie_recommendations` filter Jellyfin's suggestions; recommendations without `libraryId` are computed per allowed library, so no baseline movie or person comes from another library. `jellyfin_list_sessions` still lists the user's devices, but a session playing an item outside the allowed libraries shows no `nowPlaying` and position 0; playback commands still work on it, while switching its audio or subtitle track answers `Item not found`.

### Sessions

`playback` tools act on active, remote-controllable sessions. A token can control sessions of its own user. Controlling another user's session requires both the `admin` scope and the Jellyfin permission "Allow remote control of other users" (`EnableRemoteControlOfOtherUsers`) on the token's user. Commands are sent without a controlling session, which makes Jellyfin skip its own permission check, so the plugin enforces ownership itself. A session you may not control returns the same `Session not found` as a wrong id.

### Admin views

`jellyfin_server_status`, `jellyfin_list_all_sessions` and `jellyfin_activity_log` are read-only and need the `admin` scope, so only administrators see them. They show other users' activity (who is watching what, sign-ins, errors) and the server's folder paths and disk space, which an administrator can already see in Jellyfin's dashboard. `jellyfin_list_all_sessions` does not return client IP addresses, but Jellyfin writes the client IP into the short overview of sign-in and session activity entries, so `jellyfin_activity_log` shows it, as the dashboard does. In `jellyfin_list_all_sessions`, an item the administrator cannot see in their own libraries is shown only by id and name.

### Destructive tools

- `jellyfin_manage_playlist` can delete playlists permanently.
- `jellyfin_run_task` can start tasks that delete cache, log or transcode files or clean the database. It is annotated destructive and refuses the plugin update task (`PluginUpdates`), which installs third-party code.
- `jellyfin_refresh_item` can overwrite metadata and images.

MCP clients are expected to ask for confirmation on tools annotated destructive; keep that confirmation enabled.

## Request hardening

- `POST /mcp` only; `GET` and `DELETE` answer 405. Maximum body 1 MiB (413 above).
- Failed authentication is rate limited: more than 10 failures per minute from one IP answers 429 with `Retry-After: 60`. To bound memory, at most 10 000 addresses are tracked; when that cap is reached, new addresses are not tracked and the limiter fails open for them. This cap only keeps an address flood from locking out legitimate clients; it does not change the proxy caveat below.
- A blocked IP gets 429 even when it presents a valid token. This is by design; configure Known Proxies (below) so one client's failures do not block others.
- `Origin` validation (required by the MCP transport) runs before authentication and keeps pages on other sites from calling `/mcp` from a browser. Requests without an `Origin` header (Claude Code, Claude Desktop, scripts) are allowed. A browser origin is allowed when its host equals the host the request was sent to (scheme and port ignored, so TLS-terminating proxies work) or when it is listed in **Allowed origins**; otherwise the answer is 403 with an empty body, whatever the token. If a reverse proxy rewrites the `Host` header, list the public origin of any browser-based client. The same-host rule does not stop DNS rebinding (a rebound page's origin and host are both the attacker's name); the bearer token does, because such a page cannot obtain or send it.
- With `MCP-Protocol-Version: 2026-07-28`, the `Mcp-Method` and `Mcp-Name` headers must match the body (400 otherwise), and unknown versions are rejected with 400.
- The failure count is per remote IP. Behind a reverse proxy, configure Jellyfin's **Known Proxies** so the real client address is used; otherwise all clients share the proxy's address and a few failed attempts block everyone.
- Playlist `remove_items` only accepts entry ids that belong to the playlist and whose item is visible to the user (`IsVisible(user)` on the playlist's own entries), so hidden items cannot be probed through it.
- Argument validation: malformed arguments return `isError` results naming the argument; `limit` is clamped; id lists are capped (100).
- Error messages do not leak server internals; unexpected failures are reduced to a generic message.

## Deployment guidance

- Prefer a trusted LAN or VPN. If the server is reachable from the internet, put it behind HTTPS (tokens travel in a header) and consider restricting `/mcp` at the proxy by IP.
- Use one token per client, scoped minimally, with an expiry.
- Create a dedicated, low-privilege Jellyfin user for assistants that do not need your personal watch state, and limit its libraries. To keep your own user but hide some libraries from one client, limit that client's token to the libraries it needs.
- Revoke tokens you no longer use. The plugin page shows prefix and last-used time to identify them.
- Turn on **Log tool calls** if you want an audit trail.

## Threat model

| Threat | Mitigation |
|---|---|
| Token theft | Hashed storage, expiry, instant revocation, minimal scopes, HTTPS/VPN guidance. A stolen token gives only that user's access and scopes. |
| Token guessing | 256 bits of randomness plus the per-IP failure limiter. |
| Privilege escalation to admin | `admin` scope only for administrators, re-checked on every request. |
| Access to hidden libraries or rated-out content | User-aware item lookups for every id; hidden looks like missing. |
| A library-limited token reaching other libraries | Library check after every lookup, `TopParentIds` on every query, per-item checks for playlists, collections and by-name items, no `admin` scope. |
| Controlling other people's playback | Session ownership, plus admin scope and remote-control permission for foreign sessions. |
| Tampering with tokens via the generic plugin config API | `UpdateConfiguration` cannot change tokens. |
| Prompt injection through media metadata | Not prevented by the plugin: text in media metadata (titles, overviews) is passed to the assistant and may contain injected instructions. Mitigations are least-privilege scopes, destructive-tool annotations and client-side confirmation of tool calls. |
| Denial of service | 1 MiB body cap, failure limiter, bounded limiter memory, capped page sizes and id lists. |
| Plugin installing third-party code | `PluginUpdates` task cannot be run through MCP. |

Out of scope: a compromised Jellyfin server or host, and an attacker who is already a Jellyfin administrator.

## Reporting vulnerabilities

Please report security issues privately through GitHub security advisories on the repository rather than in a public issue.
