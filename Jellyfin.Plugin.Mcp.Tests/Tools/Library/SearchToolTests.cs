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
using Jellyfin.Plugin.Mcp.Tests.Auth;
using Jellyfin.Plugin.Mcp.Tools;
using Jellyfin.Plugin.Mcp.Tools.Library;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.Library;
using MediaBrowser.Model.Querying;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Mcp.Tests.Tools.Library;

public class SearchToolTests
{
    private readonly User _user = TestUsers.Create();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<ILibraryManager> _library = new(MockBehavior.Strict);
    private readonly Mock<IUserDataManager> _userData = new();
    private readonly Mock<IUserViewManager> _views = new();
    private readonly Mock<IPluginSettings> _settings = new();
    private readonly Mock<ILocalizationManager> _localization = new();
    private readonly FakeSearch _search = new();
    private readonly Guid _allowedRoot = Guid.NewGuid();
    private readonly List<BaseItem> _items = [];
    private readonly List<InternalItemsQuery> _queries = [];
    private readonly McpPrincipal _principal;

    public SearchToolTests()
    {
        _users.Setup(u => u.GetUserById(_user.Id)).Returns(_user);
        _settings.SetupGet(s => s.MaxPageSize).Returns(50);
        _principal = new McpPrincipal(_user.Id, new HashSet<string> { McpScopes.Library });

        // Like LibraryManager.AddUserToQuery: once ItemIds is set, the user's libraries are no longer applied.
        _library.Setup(l => l.ConfigureUserAccess(It.IsAny<InternalItemsQuery>(), _user))
            .Callback<InternalItemsQuery, User>((q, _) =>
            {
                Assert.Empty(q.ItemIds);
                q.TopParentIds = [_allowedRoot];
            });
        _library.Setup(l => l.GetItemsResult(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(_queries.Add)
            .Returns<InternalItemsQuery>(q =>
            {
                var hits = _items.Where(i => q.ItemIds.Length == 0 || q.ItemIds.Contains(i.Id)).ToList();
                return new QueryResult<BaseItem>(0, hits.Count, hits);
            });
    }

    private SearchTool Tool() => new(_users.Object, _settings.Object, _userData.Object, _library.Object, new ItemLookup(_library.Object, _views.Object), _search.Object, _localization.Object);

    private Task<ToolResult> Run(string json) => Tool().ExecuteAsync(new ToolArguments(JsonDocument.Parse(json).RootElement.Clone()), _principal, CancellationToken.None);

    private Movie Found(string name, float score)
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = name };
        _items.Add(movie);
        _search.Add(movie.Id, score);
        return movie;
    }

    private static List<string?> Names(ToolResult result)
        => JsonDocument.Parse(result.Text).RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString()).ToList();

    private static int Total(ToolResult result) => JsonDocument.Parse(result.Text).RootElement.GetProperty("totalCount").GetInt32();

    [Fact]
    public async Task Text_SendsUserTypesAndLimitToSearchManager()
    {
        await Run("""{"query":"matrix","types":["movie"]}""");

        var q = Assert.Single(_search.Queries);
        Assert.Equal("matrix", q.SearchTerm);
        Assert.Equal(_user.Id, q.UserId);
        Assert.Equal(new[] { BaseItemKind.Movie }, q.IncludeItemTypes);
        Assert.Equal(500, q.Limit);
        Assert.Null(q.ParentId);
    }

    [Fact]
    public async Task Text_WithLibrary_ScopesBothQueries()
    {
        var library = Guid.NewGuid();
        _views.Setup(v => v.GetUserViews(It.IsAny<UserViewQuery>())).Returns(new Folder[] { new CollectionFolder { Id = library } });
        Found("A", 50);

        await Run($$"""{"query":"a","libraryId":"{{library}}"}""");

        Assert.Equal(library, Assert.Single(_search.Queries).ParentId);
        Assert.Equal(library, Assert.Single(_queries).ParentId);
    }

    // Search providers match the parents stored with an item, which are never views, and by-name artists have none.
    [Theory]
    [InlineData(true, "playlist")]
    [InlineData(false, "music_artist")]
    public async Task Text_WithLibraryProvidersCannotMatch_ScopesOnlyTheItemQuery(bool isView, string type)
    {
        var library = Guid.NewGuid();
        Folder folder = isView ? new UserView { Id = library } : new CollectionFolder { Id = library };
        _views.Setup(v => v.GetUserViews(It.IsAny<UserViewQuery>())).Returns(new[] { folder });
        Found("A", 50);

        await Run($$"""{"query":"a","types":["{{type}}"],"libraryId":"{{library}}"}""");

        Assert.Null(Assert.Single(_search.Queries).ParentId);
        Assert.Equal(library, Assert.Single(_queries).ParentId);
    }

    [Fact]
    public async Task Text_WithoutTypes_ExcludesContainersAndByNameKindsButNotArtists()
    {
        Found("A", 50);

        await Run("""{"query":"a"}""");

        BaseItemKind[] expected =
        [
            BaseItemKind.Playlist, BaseItemKind.BoxSet, BaseItemKind.Person,
            BaseItemKind.Genre, BaseItemKind.MusicGenre, BaseItemKind.Studio,
        ];
        Assert.Equal(expected.Order(), Assert.Single(_search.Queries).ExcludeItemTypes.Order());
        Assert.Null(Assert.Single(_queries).IncludeItemsByName);
    }

    [Fact]
    public async Task Text_ScopesAccessBeforeSelectingIds()
    {
        var a = Found("A", 50);

        await Run("""{"query":"a","limit":5,"startIndex":0}""");

        var q = Assert.Single(_queries);
        Assert.Same(_user, q.User);
        Assert.Equal(new[] { _allowedRoot }, q.TopParentIds);
        Assert.Equal(new[] { a.Id }, q.ItemIds);
        Assert.Null(q.SearchTerm);
        Assert.Null(q.Limit);
        Assert.Null(q.StartIndex);
    }

    [Fact]
    public async Task Text_OrdersByScoreThenName()
    {
        // The library answers in name order, which the query must ask for.
        Found("A", 50);
        Found("B", 50);
        Found("C", 100);

        var result = await Run("""{"query":"x"}""");

        Assert.Equal(new[] { "C", "A", "B" }, Names(result));
        Assert.Equal((ItemSortBy.SortName, SortOrder.Ascending), Assert.Single(Assert.Single(_queries).OrderBy));
        SchemaAssert.Conforms(Tool(), result);
    }

    [Fact]
    public async Task Text_DuplicateAndMissingCandidates_AreHandled()
    {
        var a = Found("A", 10);
        Found("B", 50);
        _search.Add(a.Id, 90);
        _search.Add(Guid.NewGuid(), 99);

        var result = await Run("""{"query":"x"}""");

        Assert.Equal(new[] { "A", "B" }, Names(result));
        Assert.Equal(2, Total(result));
    }

    [Theory]
    [InlineData(1, new[] { "B" })]
    [InlineData(10, new string[0])]
    public async Task Text_PagesInMemory(int startIndex, string[] expected)
    {
        Found("A", 90);
        Found("B", 80);
        Found("C", 70);

        var result = await Run($$"""{"query":"x","limit":1,"startIndex":{{startIndex}}}""");

        Assert.Equal(expected, Names(result));
        Assert.Equal(3, Total(result));
    }

    [Fact]
    public async Task Text_NoCandidates_IsEmptyPage()
    {
        var result = await Run("""{"query":"x"}""");

        Assert.Equal(0, Total(result));
        Assert.Empty(Names(result));
        Assert.Empty(_queries);
        SchemaAssert.Conforms(Tool(), result);
    }

    private async Task<ToolException> Fails(string json) => await Assert.ThrowsAsync<ToolException>(() => Run(json));

    private void Language(string two, string[] three, params string[] spokenAs)
    {
        foreach (var name in spokenAs)
        {
            _localization.Setup(l => l.FindLanguageInfo(name)).Returns(new CultureDto(name, name, two, three));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"query\":\"x\",")]
    public async Task Filters_MapToQuery(string text)
    {
        Found("A", 50);

        await Run($$"""{{{text}}"played":false,"favorite":true,"minCommunityRating":7.5,"is4k":true}""");

        var q = Assert.Single(_queries);
        Assert.False(q.IsPlayed);
        Assert.True(q.IsFavorite);
        Assert.Equal(7.5, q.MinCommunityRating);
        Assert.True(q.Is4K);
        Assert.False(q.IncludeOwnedItems);
        Assert.False(q.IsVirtualItem);
    }

    [Theory]
    [InlineData("es")]
    [InlineData("spa")]
    [InlineData(" Spanish ")]
    public async Task Languages_ExpandToAllStoredCodes(string language)
    {
        Language("es", ["spa"], "es", "spa", "Spanish");

        await Run($$"""{"audioLanguages":["{{language}}"]}""");
        await Run($$"""{"subtitleLanguages":["{{language}}"]}""");

        Assert.Equal(new[] { "es", "spa" }, _queries[0].AudioLanguages);
        Assert.Empty(_queries[0].SubtitleLanguages);
        Assert.Equal(new[] { "es", "spa" }, _queries[1].SubtitleLanguages);
        Assert.Empty(_queries[1].AudioLanguages);
    }

    [Fact]
    public async Task Languages_SeveralValuesAndCodes_AreCombinedOnce()
    {
        Language("de", ["ger", "deu"], "german", "de");

        await Run("""{"audioLanguages":["german","de","UND"]}""");

        Assert.Equal(new[] { "de", "ger", "deu", "und" }, Assert.Single(_queries).AudioLanguages);
    }

    // Jellyfin stores the regional code for external files such as Movie.pt-BR.srt.
    [Theory]
    [InlineData("pt", "pt", "por", "pt-pt", "pt-br")]
    [InlineData("pt-BR", "pt-br", "por")]
    public async Task Languages_IncludeRegionalCodes(string language, params string[] expected)
    {
        CultureDto portuguese = new("Portuguese", "Portuguese", "pt", ["por"]);
        CultureDto brazilian = new("pt-br", "Portuguese (Brazil)", "pt-br", ["por"]);
        _localization.Setup(l => l.FindLanguageInfo("pt")).Returns(portuguese);
        _localization.Setup(l => l.FindLanguageInfo("pt-BR")).Returns(brazilian);
        _localization.Setup(l => l.GetCultures()).Returns([portuguese, new CultureDto("pt-pt", "Portuguese (Portugal)", "pt-pt", ["por"]), brazilian, new CultureDto("None", "None", string.Empty, ["xxx"])]);

        await Run($$"""{"subtitleLanguages":["{{language}}"]}""");

        Assert.Equal(expected, Assert.Single(_queries).SubtitleLanguages);
    }

    // Jellyfin 12.4 only matches its full display names, such as "Spanish; Castilian".
    [Theory]
    [InlineData("Spanish", "es", "spa", "es-419")]
    [InlineData("castilian", "es", "spa", "es-419")]
    [InlineData("Greek", "el", "ell")]
    [InlineData("Occitan", "oc", "oci")]
    [InlineData("Dutch", "nl", "nld", "dut")]
    public async Task Languages_CommonName_MatchesLongDisplayName(string language, params string[] expected)
    {
        _localization.Setup(l => l.GetCultures()).Returns(
        [
            new CultureDto("Dutch, Middle (ca.1050-1350)", "Dutch, Middle (ca.1050-1350)", string.Empty, ["dum"]),
            new CultureDto("Dutch; Flemish", "Dutch; Flemish", "nl", ["nld", "dut"]),
            new CultureDto("Spanish; Castilian", "Spanish; Castilian", "es", ["spa"]),
            new CultureDto("Spanish; Latin", "Spanish; Latin", "es-419", ["spa"]),
            new CultureDto("Greek, Modern (1453-)", "Greek, Modern (1453-)", "el", ["ell"]),
            new CultureDto("Occitan (post 1500); Provençal", "Occitan (post 1500); Provençal", "oc", ["oci"]),
        ]);

        await Run($$"""{"audioLanguages":["{{language}}"]}""");

        Assert.Equal(expected, Assert.Single(_queries).AudioLanguages);
    }

    [Theory]
    [InlineData("Modern")]
    [InlineData("1453-")]
    public async Task Languages_PartOfAName_IsNotALanguage(string language)
    {
        _localization.Setup(l => l.GetCultures()).Returns([new CultureDto("Greek, Modern (1453-)", "Greek, Modern (1453-)", "el", ["ell"])]);

        await Fails($$"""{"audioLanguages":["{{language}}"]}""");
    }

    [Theory]
    [InlineData("klingonish")]
    [InlineData(" ")]
    public async Task Languages_UnknownOrBlank_IsError(string language)
    {
        Assert.Equal("Invalid argument 'audioLanguages': unknown language", (await Fails($$"""{"audioLanguages":["{{language}}"]}""")).Message);
        Assert.Equal("Invalid argument 'subtitleLanguages': unknown language", (await Fails($$"""{"query":"x","subtitleLanguages":["{{language}}"]}""")).Message);
        Assert.Empty(_queries);
    }

    [Theory]
    [InlineData("""{"played":false}""")]
    [InlineData("""{"query":"  ","played":false}""")]
    public async Task NoText_DefaultsToMoviesAndSeriesByName(string json)
    {
        await Run(json);

        var q = Assert.Single(_queries);
        Assert.Equal(new[] { BaseItemKind.Movie, BaseItemKind.Series }, q.IncludeItemTypes);
        Assert.Equal((ItemSortBy.SortName, SortOrder.Ascending), Assert.Single(q.OrderBy));
        Assert.Equal(20, q.Limit);
        Assert.Equal(0, q.StartIndex);
        Assert.Empty(q.ItemIds);
        Assert.Empty(_search.Queries);
    }

    [Fact]
    public async Task NoText_KeepsRequestedTypes()
    {
        Found("Song", 0);

        var result = await Run("""{"types":["audio"],"limit":7,"startIndex":3}""");

        var q = Assert.Single(_queries);
        Assert.Equal(new[] { BaseItemKind.Audio }, q.IncludeItemTypes);
        Assert.Equal(7, q.Limit);
        Assert.Equal(3, q.StartIndex);
        SchemaAssert.Conforms(Tool(), result);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"query":" "}""")]
    [InlineData("""{"sortBy":"name","limit":5}""")]
    public async Task NoCriteria_IsError(string json)
        => Assert.Equal("Provide 'query' or at least one filter", (await Fails(json)).Message);

    [Theory]
    [InlineData("name", ItemSortBy.SortName)]
    [InlineData("date_added", ItemSortBy.DateCreated)]
    [InlineData("premiere_date", ItemSortBy.PremiereDate)]
    [InlineData("community_rating", ItemSortBy.CommunityRating)]
    [InlineData("runtime", ItemSortBy.Runtime)]
    public async Task SortBy_MapsToJellyfinOrder(string sortBy, ItemSortBy expected)
    {
        await Run($$"""{"played":false,"sortBy":"{{sortBy}}","sortOrder":"desc"}""");

        var order = Assert.Single(_queries).OrderBy;
        Assert.Equal((expected, SortOrder.Descending), order[0]);
        if (expected == ItemSortBy.SortName)
        {
            Assert.Single(order);
        }
        else
        {
            Assert.Equal((ItemSortBy.SortName, SortOrder.Ascending), order[1]);
        }
    }

    [Fact]
    public async Task SortBy_Random_IsTheOnlyOrder()
    {
        await Run("""{"played":false,"sortBy":"random"}""");

        Assert.Equal(ItemSortBy.Random, Assert.Single(Assert.Single(_queries).OrderBy).OrderBy);
    }

    [Fact]
    public async Task Text_WithExplicitSort_KeepsQueryOrder()
    {
        Found("Short", 10);
        Found("Long", 90);

        var result = await Run("""{"query":"x","sortBy":"runtime"}""");

        Assert.Equal(new[] { "Short", "Long" }, Names(result));
    }

    [Theory]
    [InlineData("""{"minCommunityRating":-1}""", "'minCommunityRating'")]
    [InlineData("""{"minCommunityRating":11}""", "'minCommunityRating'")]
    [InlineData("""{"is4k":false}""", "'is4k'")]
    [InlineData("""{"played":true,"sortBy":"relevance"}""", "'sortBy'")]
    [InlineData("""{"query":"x","sortOrder":"desc"}""", "'sortOrder'")]
    [InlineData("""{"query":"x","sortBy":"relevance","sortOrder":"asc"}""", "'sortOrder'")]
    [InlineData("""{"played":true,"sortBy":"random","sortOrder":"asc"}""", "'sortOrder'")]
    public async Task InvalidArguments_NameTheArgument(string json, string expected)
    {
        Assert.Contains(expected, (await Fails(json)).Message, StringComparison.Ordinal);
        Assert.Empty(_queries);
        Assert.Empty(_search.Queries);
    }

    [Fact]
    public void GetVisibleCandidates_PresetItemIdsOrOtherUser_Throws()
    {
        var scope = ScopedUser.Unrestricted(_user);

        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(_user) { ItemIds = [Guid.NewGuid()] }, scope, [Guid.NewGuid()]));
        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(TestUsers.Create()), scope, [Guid.NewGuid()]));
        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(), scope, [Guid.NewGuid()]));
    }
}
