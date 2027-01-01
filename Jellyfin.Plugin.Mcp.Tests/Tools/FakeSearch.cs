using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Moq;

namespace Jellyfin.Plugin.Mcp.Tests.Tools;

/// <summary>
/// A search manager that answers every search with fixed candidates and records what it was asked.
/// </summary>
internal sealed class FakeSearch
{
    private readonly Mock<ISearchManager> _manager = new(MockBehavior.Strict);
    private readonly List<SearchResult> _results = [];

    public FakeSearch()
    {
        _manager.Setup(m => m.GetSearchResultsAsync(It.IsAny<SearchProviderQuery>(), It.IsAny<CancellationToken>()))
            .Callback<SearchProviderQuery, CancellationToken>((q, _) => Queries.Add(q))
            .Returns(() => Task.FromResult<IReadOnlyList<SearchResult>>(_results.ToList()));
    }

    public ISearchManager Object => _manager.Object;

    public List<SearchProviderQuery> Queries { get; } = [];

    public static FakeSearch Finding(params BaseItem[] items)
    {
        var search = new FakeSearch();
        foreach (var item in items)
        {
            search.Add(item.Id, 50);
        }

        return search;
    }

    public void Add(Guid id, float score) => _results.Add(new SearchResult(id, score));
}
