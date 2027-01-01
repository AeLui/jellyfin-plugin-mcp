using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Mcp.Configuration;
using Jellyfin.Plugin.Mcp.Mcp;
using Jellyfin.Plugin.Mcp.Tests.Auth;
using Jellyfin.Plugin.Mcp.Tools;
using Jellyfin.Plugin.Mcp.Tools.Library;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaSegments;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.Mcp.Tests.Tools.Library;

public class ChaptersToolTests
{
    private readonly User _user = TestUsers.Create();
    private readonly Mock<IUserManager> _users = new();
    private readonly Mock<ILibraryManager> _library = new(MockBehavior.Strict);
    private readonly Mock<IPluginSettings> _settings = new();
    private readonly Mock<IChapterManager> _chapters = new(MockBehavior.Strict);
    private readonly Mock<IMediaSegmentManager> _segments = new(MockBehavior.Strict);
    private readonly LibraryOptions _options = new();
    private readonly McpPrincipal _principal;

    public ChaptersToolTests()
    {
        _users.Setup(u => u.GetUserById(_user.Id)).Returns(_user);
        _settings.SetupGet(s => s.MaxPageSize).Returns(50);
        _principal = new McpPrincipal(_user.Id, new HashSet<string> { McpScopes.Library });
    }

    private GetChaptersTool Tool() => new(
        _users.Object,
        _settings.Object,
        new Mock<IUserDataManager>().Object,
        _library.Object,
        new ItemLookup(_library.Object, new Mock<IUserViewManager>().Object),
        _chapters.Object,
        _segments.Object);

    private Task<ToolResult> Run(Guid id)
        => Tool().ExecuteAsync(new ToolArguments(JsonDocument.Parse($$"""{"itemId":"{{id}}"}""").RootElement.Clone()), _principal, CancellationToken.None);

    private async Task<JsonElement> Read(BaseItem item, ChapterInfo[] chapters, params MediaSegmentDto[] segments)
    {
        _library.Setup(l => l.GetItemById<BaseItem>(item.Id, _user)).Returns(item);
        _library.Setup(l => l.GetLibraryOptions(item)).Returns(_options);
        _chapters.Setup(c => c.GetChapters(item.Id)).Returns(chapters);

        // Strict: only the item's own options, no type filter and the provider filter on will match.
        _segments.Setup(s => s.GetSegmentsAsync(item, null, _options, true)).ReturnsAsync(segments);

        var result = await Run(item.Id);

        SchemaAssert.Conforms(Tool(), result);
        return JsonDocument.Parse(result.Text).RootElement;
    }

    private static Movie Movie() => new() { Id = Guid.NewGuid(), Name = "Chapter House" };

    private static long Ticks(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    private static MediaSegmentDto Segment(MediaSegmentType type, double start, double end)
        => new() { Id = Guid.NewGuid(), Type = type, StartTicks = Ticks(start), EndTicks = Ticks(end) };

    [Fact]
    public async Task Chapters_AreSortedAndNumbered()
    {
        var movie = Movie();

        var root = await Read(movie, [new ChapterInfo { StartPositionTicks = Ticks(253) }, new ChapterInfo { Name = "Opening" }]);

        Assert.Equal(movie.Id.ToString("N"), root.GetProperty("itemId").GetString());
        var chapters = root.GetProperty("chapters").EnumerateArray().ToList();
        Assert.Equal(new[] { 1, 2 }, chapters.Select(c => c.GetProperty("number").GetInt32()));
        Assert.Equal(new[] { 0m, 4.217m }, chapters.Select(c => c.GetProperty("startMinutes").GetDecimal()));
        Assert.Equal("Opening", chapters[0].GetProperty("name").GetString());
        Assert.False(chapters[1].TryGetProperty("name", out _));
    }

    [Fact]
    public async Task Segments_RoundEndUp()
    {
        var root = await Read(Movie(), [], Segment(MediaSegmentType.Intro, 90, 180.2));

        var intro = Assert.Single(root.GetProperty("segments").EnumerateArray());
        Assert.Equal("intro", intro.GetProperty("type").GetString());
        Assert.Equal(1.5m, intro.GetProperty("startMinutes").GetDecimal());
        Assert.Equal(3.004m, intro.GetProperty("endMinutes").GetDecimal());
    }

    [Fact]
    public async Task Segments_AreSorted_AndInvalidOnesDropped()
    {
        var root = await Read(
            Movie(),
            [],
            Segment(MediaSegmentType.Outro, 3000, 3100),
            Segment(MediaSegmentType.Intro, 60, 90),
            Segment(MediaSegmentType.Recap, 5, 5));

        Assert.Equal(new[] { "intro", "outro" }, root.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("type").GetString()));
    }

    public static TheoryData<BaseItem> Playable() => new()
    {
        new Movie { Id = Guid.NewGuid() },
        new Episode { Id = Guid.NewGuid() },
        new Audio { Id = Guid.NewGuid() },
        new AudioBook { Id = Guid.NewGuid() },
    };

    [Theory]
    [MemberData(nameof(Playable))]
    public async Task VideoAndAudio_WithoutData_ReturnEmptyLists(BaseItem item)
    {
        var root = await Read(item, []);

        Assert.Equal(0, root.GetProperty("chapters").GetArrayLength());
        Assert.Equal(0, root.GetProperty("segments").GetArrayLength());
    }

    public static TheoryData<BaseItem> Others() => new()
    {
        new Series { Id = Guid.NewGuid() },
        new MusicAlbum { Id = Guid.NewGuid() },
    };

    [Theory]
    [MemberData(nameof(Others))]
    public async Task OtherTypes_AreRejected(BaseItem item)
    {
        _library.Setup(l => l.GetItemById<BaseItem>(item.Id, _user)).Returns(item);

        var ex = await Assert.ThrowsAsync<ToolException>(() => Run(item.Id));

        Assert.Equal("Chapters are only available for video and audio items", ex.Message);
    }

    [Fact]
    public async Task HiddenItem_IsNotFound()
    {
        var id = Guid.NewGuid();
        _library.Setup(l => l.GetItemById<BaseItem>(id, _user)).Returns((BaseItem?)null);

        var ex = await Assert.ThrowsAsync<ToolException>(() => Run(id));

        Assert.Equal("Item not found", ex.Message);
        _chapters.VerifyNoOtherCalls();
        _segments.VerifyNoOtherCalls();
    }
}
