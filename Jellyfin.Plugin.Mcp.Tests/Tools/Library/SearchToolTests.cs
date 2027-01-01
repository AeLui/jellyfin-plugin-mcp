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

    private SearchTool Tool() => new(_users.Object, _settings.Object, _userData.Object, _library.Object, new ItemLookup(_library.Object, _views.Object), _search.Object);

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

    [Fact]
    public async Task Text_WithoutTypes_ExcludesContainersAndByNameKinds()
    {
        Found("A", 50);

        await Run("""{"query":"a"}""");

        BaseItemKind[] expected =
        [
            BaseItemKind.Playlist, BaseItemKind.BoxSet, BaseItemKind.MusicArtist, BaseItemKind.Person,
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

    [Fact]
    public void GetVisibleCandidates_PresetItemIdsOrOtherUser_Throws()
    {
        var scope = ScopedUser.Unrestricted(_user);

        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(_user) { ItemIds = [Guid.NewGuid()] }, scope, [Guid.NewGuid()]));
        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(TestUsers.Create()), scope, [Guid.NewGuid()]));
        Assert.Throws<InvalidOperationException>(() => _library.Object.GetVisibleCandidates(new InternalItemsQuery(), scope, [Guid.NewGuid()]));
    }
}
