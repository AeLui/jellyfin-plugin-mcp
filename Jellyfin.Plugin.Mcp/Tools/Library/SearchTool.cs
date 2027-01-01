using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mcp.Configuration;
using Jellyfin.Plugin.Mcp.Mcp;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.Mcp.Tools.Library;

/// <summary>
/// Searches the library.
/// </summary>
public sealed class SearchTool : LibraryToolBase
{
    private const int MinYear = 1880;
    private const int MaxYearSpan = 200;

    // Search providers return ranked candidates, not pages; filters, access checks and paging apply to this many.
    private const int MaxCandidates = 500;

    // Left out of untyped searches, which never return them, so they do not use up candidates.
    private static readonly BaseItemKind[] ByNameKinds =
        [BaseItemKind.Person, BaseItemKind.Genre, BaseItemKind.MusicGenre, BaseItemKind.Studio];

    private static readonly JsonElement Schema = JsonDocument.Parse(
        """
        {"type":"object","properties":{
        "query":{"type":"string","description":"Text to search for. Optional when at least one filter is given."},
        "types":{"type":"array","items":{"type":"string","enum":["movie","series","season","episode","audio","music_album","music_artist","playlist","box_set"]},"description":"Restrict to these item types. Playlists and collections (playlist, box_set) are only returned when requested here. Without query the default is movie and series, so name the types to list music or episodes."},
        "genres":{"type":"array","items":{"type":"string"},"description":"Restrict to these genres."},
        "yearFrom":{"type":"integer","description":"Earliest production year; without yearTo runs to the current year."},
        "yearTo":{"type":"integer","description":"Latest production year; without yearFrom starts at 1880."},
        "libraryId":{"type":"string","description":"Restrict to one library (GUID)."},
        "played":{"type":"boolean","description":"true for watched items, false for unwatched ones."},
        "favorite":{"type":"boolean","description":"true for the user's favorites, false for the rest."},
        "minCommunityRating":{"type":"number","minimum":0,"maximum":10,"description":"Lowest community rating; items without a rating are left out."},
        "is4k":{"type":"boolean","enum":[true],"description":"Only items available in 4K."},
        "audioLanguages":{"type":"array","items":{"type":"string"},"description":"Audio in any of these languages: ISO code or English name (es, spa, Spanish), or und for unknown. A series matches when at least one episode does."},
        "subtitleLanguages":{"type":"array","items":{"type":"string"},"description":"Subtitles in any of these languages, given like audioLanguages."},
        "sortBy":{"type":"string","enum":["relevance","name","date_added","premiere_date","community_rating","runtime","random"],"description":"Default relevance with query, name without."},
        "sortOrder":{"type":"string","enum":["asc","desc"],"description":"Default asc. Not for relevance or random."},
        "limit":{"type":"integer","description":"Page size, default 20."},
        "startIndex":{"type":"integer","description":"Offset of the first result, default 0."}}}
        """).RootElement.Clone();

    private readonly ILibraryManager _libraryManager;
    private readonly ItemLookup _lookup;
    private readonly ISearchManager _searchManager;
    private readonly ILocalizationManager _localization;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchTool"/> class.
    /// </summary>
    /// <param name="userManager">The user manager.</param>
    /// <param name="settings">The plugin settings.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="lookup">The visibility-checked item lookup.</param>
    /// <param name="searchManager">The search manager, which asks the installed search providers.</param>
    /// <param name="localization">The localization manager, for language names and codes.</param>
    public SearchTool(IUserManager userManager, IPluginSettings settings, IUserDataManager userDataManager, ILibraryManager libraryManager, ItemLookup lookup, ISearchManager searchManager, ILocalizationManager localization)
        : base(userManager, settings, userDataManager)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _searchManager = searchManager;
        _localization = localization;
    }

    private enum SearchType
    {
        Movie,
        Series,
        Season,
        Episode,
        Audio,
        MusicAlbum,
        MusicArtist,
        Playlist,
        BoxSet,
    }

    private enum SortKey
    {
        Relevance,
        Name,
        DateAdded,
        PremiereDate,
        CommunityRating,
        Runtime,
        Random,
    }

    private enum SortDirection
    {
        Asc,
        Desc,
    }

    /// <inheritdoc />
    public override string Name => "jellyfin_search";

    /// <inheritdoc />
    public override string Title => "Search library";

    /// <inheritdoc />
    public override string Description => "Search the library by text, by filters (type, genre, year, watched, favorite, rating, 4K, audio or subtitle language) or both, with sorting.";

    /// <inheritdoc />
    public override JsonElement InputSchema => Schema;

    /// <inheritdoc />
    public override JsonElement? OutputSchema => OutputSchemas.ItemPage;

    /// <inheritdoc />
    public override async Task<ToolResult> ExecuteAsync(ToolArguments args, McpPrincipal principal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var text = args.GetString("query");
        var term = string.IsNullOrWhiteSpace(text) ? null : text;
        var filters = ParseFilters(args);
        var libraryId = args.GetGuid("libraryId");
        var (startIndex, limit) = args.GetPaging(MaxPageSize);
        if (term is null && libraryId is null && !filters.Any)
        {
            throw new ToolException("Provide 'query' or at least one filter");
        }

        var sortBy = args.GetEnum<SortKey>("sortBy") ?? (term is null ? SortKey.Name : SortKey.Relevance);
        var order = Order(sortBy, args.GetEnum<SortDirection>("sortOrder"), term is not null);
        var scope = GetScopedUser(principal);
        var user = scope.User;
        var library = libraryId is null ? null : _lookup.EnsureUserLibrary(scope, libraryId.Value);

        var query = BuildQuery(user, filters, libraryId, order);
        if (term is null)
        {
            if (query.IncludeItemTypes.Length == 0)
            {
                // An untyped listing would mix in seasons, episodes and folders.
                query.IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series];
            }

            query.StartIndex = startIndex;
            query.Limit = limit;
            var result = _libraryManager.GetVisibleItemsResult(query, scope);
            return ToolResult.Json(Page(user, result.TotalRecordCount, result.Items));
        }

        if (query.IncludeItemTypes.Length == 0)
        {
            // Playlists and collections are only searched when asked for by type, where they are checked per user.
            query.ExcludeItemTypes = VisibleItems.ExcludedKinds();
        }

        var scores = await FindCandidatesAsync(term, query, library, ct).ConfigureAwait(false);
        var matches = _libraryManager.GetVisibleCandidates(query, scope, scores.Keys);
        if (sortBy == SortKey.Relevance)
        {
            // OrderByDescending is stable, so equal scores keep the name order of the query.
            matches = matches.OrderByDescending(i => scores.GetValueOrDefault(i.Id)).ToList();
        }

        return ToolResult.Json(Page(user, matches.Count, matches.Skip(startIndex).Take(limit)));
    }

    private static InternalItemsQuery BuildQuery(User user, Filters filters, Guid? libraryId, (ItemSortBy OrderBy, SortOrder SortOrder)[] order)
    {
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = filters.Types,
            Genres = filters.Genres,
            IsPlayed = filters.Played,
            IsFavorite = filters.Favorite,
            MinCommunityRating = filters.MinCommunityRating,
            Is4K = filters.Is4K,
            AudioLanguages = filters.AudioLanguages,
            SubtitleLanguages = filters.SubtitleLanguages,
            Recursive = true,

            // Without this, a search without text lists missing and unaired episodes; text providers leave them out.
            IsVirtualItem = false,
            EnableTotalRecordCount = true,
            OrderBy = order,
        };
        if (filters.Years.Length > 0)
        {
            query.Years = filters.Years;
        }

        if (libraryId is not null)
        {
            query.ParentId = libraryId.Value;
        }

        return query;
    }

    private static (ItemSortBy OrderBy, SortOrder SortOrder)[] Order(SortKey sortBy, SortDirection? direction, bool hasText)
    {
        if (sortBy == SortKey.Relevance && !hasText)
        {
            throw new ToolException("Invalid argument 'sortBy': relevance needs 'query'");
        }

        if (direction is not null && sortBy is SortKey.Relevance or SortKey.Random)
        {
            throw new ToolException("Invalid argument 'sortOrder': not allowed when sorting by relevance or random");
        }

        var sortOrder = direction == SortDirection.Desc ? SortOrder.Descending : SortOrder.Ascending;
        var byName = (ItemSortBy.SortName, SortOrder.Ascending);
        return sortBy switch
        {
            SortKey.DateAdded => [(ItemSortBy.DateCreated, sortOrder), byName],
            SortKey.PremiereDate => [(ItemSortBy.PremiereDate, sortOrder), byName],
            SortKey.CommunityRating => [(ItemSortBy.CommunityRating, sortOrder), byName],
            SortKey.Runtime => [(ItemSortBy.Runtime, sortOrder), byName],
            SortKey.Random => [(ItemSortBy.Random, SortOrder.Ascending)],
            _ => [(ItemSortBy.SortName, sortOrder)],
        };
    }

    private Filters ParseFilters(ToolArguments args)
    {
        var minCommunityRating = args.GetDouble("minCommunityRating");
        if (minCommunityRating is < 0 or > 10)
        {
            throw new ToolException("Invalid argument 'minCommunityRating': must be between 0 and 10");
        }

        // Jellyfin 12.4 answers Is4K = false with no items at all, so it is refused instead of misleading the caller.
        var is4K = args.GetBool("is4k");
        if (is4K == false)
        {
            throw new ToolException("Invalid argument 'is4k': only true is supported; leave it out otherwise");
        }

        return new Filters(
            args.GetEnumArray<SearchType>("types").Select(t => Enum.Parse<BaseItemKind>(t.ToString())).Distinct().ToArray(),
            args.GetStringArray("genres"),
            YearRange(Year(args, "yearFrom"), Year(args, "yearTo")),
            args.GetBool("played"),
            args.GetBool("favorite"),
            minCommunityRating,
            is4K,
            LanguageCodes.Resolve(_localization, "audioLanguages", args.GetStringArray("audioLanguages")),
            LanguageCodes.Resolve(_localization, "subtitleLanguages", args.GetStringArray("subtitleLanguages")));
    }

    private async Task<Dictionary<Guid, float>> FindCandidatesAsync(string term, InternalItemsQuery query, Folder? library, CancellationToken ct)
    {
        // Providers match the parents stored with an item (v12.4 SqlSearchProvider). Those never include a user view
        // (Playlists, grouped libraries), and by-name artists have none, so then only the item query applies the library.
        var providerCanMatch = library is CollectionFolder && !query.IncludeItemTypes.Contains(BaseItemKind.MusicArtist);
        var results = await _searchManager.GetSearchResultsAsync(
            new SearchProviderQuery
            {
                SearchTerm = term,
                UserId = query.User!.Id,
                IncludeItemTypes = query.IncludeItemTypes,
                ExcludeItemTypes = query.IncludeItemTypes.Length == 0 ? [.. query.ExcludeItemTypes, .. ByNameKinds] : [],
                ParentId = providerCanMatch ? library!.Id : null,
                Limit = MaxCandidates,
            },
            ct).ConfigureAwait(false);
        return results.GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.Max(r => r.Score));
    }

    private static int[] YearRange(int? yearFrom, int? yearTo)
    {
        if (yearFrom is null && yearTo is null)
        {
            return [];
        }

        var from = yearFrom ?? MinYear;
        var to = yearTo ?? Math.Max(from, DateTime.UtcNow.Year);
        if (from > to)
        {
            throw new ToolException("Invalid argument 'yearFrom': must not be greater than 'yearTo'");
        }

        if (to - from >= MaxYearSpan)
        {
            throw new ToolException($"Invalid argument 'yearTo': range must span fewer than {MaxYearSpan} years");
        }

        return Enumerable.Range(from, to - from + 1).ToArray();
    }

    private static int? Year(ToolArguments args, string name)
    {
        var year = args.GetInt(name);
        return year is < 1 or > 9999
            ? throw new ToolException($"Invalid argument '{name}': must be between 1 and 9999")
            : year;
    }

    private sealed record Filters(
        BaseItemKind[] Types,
        IReadOnlyList<string> Genres,
        int[] Years,
        bool? Played,
        bool? Favorite,
        double? MinCommunityRating,
        bool? Is4K,
        IReadOnlyList<string> AudioLanguages,
        IReadOnlyList<string> SubtitleLanguages)
    {
        public bool Any => Types.Length > 0 || Genres.Count > 0 || Years.Length > 0 || Played is not null || Favorite is not null
            || MinCommunityRating is not null || Is4K is not null || AudioLanguages.Count > 0 || SubtitleLanguages.Count > 0;
    }
}
