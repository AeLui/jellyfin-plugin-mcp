using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Mcp.Configuration;
using Jellyfin.Plugin.Mcp.Mcp;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;

namespace Jellyfin.Plugin.Mcp.Tools.Library;

/// <summary>
/// Lists the chapters and media segments (intro, recap, outro, ...) of a video or audio item.
/// </summary>
public sealed class GetChaptersTool : LibraryToolBase
{
    private static readonly JsonElement Schema = JsonDocument.Parse(
        """{"type":"object","properties":{"itemId":{"type":"string","description":"Id (GUID) of a movie, episode, other video, song or audiobook."}},"required":["itemId"]}""").RootElement.Clone();

    private static readonly JsonElement ResultSchema = OutputSchemas.Object(
        "\"itemId\":{\"type\":\"string\"},"
            + "\"chapters\":" + OutputSchemas.ArrayOf(OutputSchemas.ObjectJson(
                "\"number\":{\"type\":\"integer\",\"description\":\"Position in the item, from 1.\"},\"name\":{\"type\":\"string\"},"
                    + "\"startMinutes\":{\"type\":\"number\"}",
                "number",
                "startMinutes")) + ","
            + "\"segments\":" + OutputSchemas.ArrayOf(OutputSchemas.ObjectJson(
                "\"type\":{\"type\":\"string\",\"description\":\"intro, outro, recap, preview, commercial or unknown.\"},"
                    + "\"startMinutes\":{\"type\":\"number\"},"
                    + "\"endMinutes\":{\"type\":\"number\",\"description\":\"Seek here to skip the segment.\"}",
                "type",
                "startMinutes",
                "endMinutes")),
        "itemId",
        "chapters",
        "segments");

    private readonly ILibraryManager _libraryManager;
    private readonly ItemLookup _lookup;
    private readonly IChapterManager _chapterManager;
    private readonly IMediaSegmentManager _segmentManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetChaptersTool"/> class.
    /// </summary>
    /// <param name="userManager">The user manager.</param>
    /// <param name="settings">The plugin settings.</param>
    /// <param name="userDataManager">The user data manager.</param>
    /// <param name="libraryManager">The library manager.</param>
    /// <param name="lookup">The visibility-checked item lookup.</param>
    /// <param name="chapterManager">The chapter manager.</param>
    /// <param name="segmentManager">The media segment manager.</param>
    public GetChaptersTool(IUserManager userManager, IPluginSettings settings, IUserDataManager userDataManager, ILibraryManager libraryManager, ItemLookup lookup, IChapterManager chapterManager, IMediaSegmentManager segmentManager)
        : base(userManager, settings, userDataManager)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _chapterManager = chapterManager;
        _segmentManager = segmentManager;
    }

    /// <inheritdoc />
    public override string Name => "jellyfin_get_chapters";

    /// <inheritdoc />
    public override string Title => "Get chapters and segments";

    /// <inheritdoc />
    public override string Description => "List the chapters and the intro, recap, commercial, preview and outro segments of a movie, episode, song or audiobook. Pass a startMinutes or endMinutes to jellyfin_playback_control seek.";

    /// <inheritdoc />
    public override JsonElement InputSchema => Schema;

    /// <inheritdoc />
    public override JsonElement? OutputSchema => ResultSchema;

    /// <inheritdoc />
    public override async Task<ToolResult> ExecuteAsync(ToolArguments args, McpPrincipal principal, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        var id = args.GetRequiredGuid("itemId");
        var item = _lookup.GetVisible(GetScopedUser(principal), id);
        if (item is not (Video or Audio))
        {
            throw new ToolException("Chapters are only available for video and audio items");
        }

        // The library options leave out segments of providers that are disabled for the item's library.
        var segments = await _segmentManager.GetSegmentsAsync(item, null, _libraryManager.GetLibraryOptions(item)).ConfigureAwait(false);
        return ToolResult.Json(new
        {
            itemId = item.Id.ToString("N", CultureInfo.InvariantCulture),
            chapters = _chapterManager.GetChapters(item.Id).OrderBy(c => c.StartPositionTicks).Select((c, i) => new
            {
                number = i + 1,
                name = string.IsNullOrWhiteSpace(c.Name) ? null : c.Name,
                startMinutes = Math.Round(Minutes(c.StartPositionTicks), 3),
            }).ToList(),
            segments = segments.Where(s => s.EndTicks > s.StartTicks).OrderBy(s => s.StartTicks).Select(s => new
            {
                type = SnakeCase.From(s.Type.ToString()),
                startMinutes = Math.Round(Minutes(s.StartTicks), 3),

                // Rounded up, so that seeking to the end never lands inside the segment.
                endMinutes = Math.Ceiling(Minutes(s.EndTicks) * 1000) / 1000,
            }).ToList(),
        });
    }

    // Three decimals (0.06 s), finer than the minutes of other results, because these are meant for seeking.
    private static decimal Minutes(long ticks) => (decimal)ticks / TimeSpan.TicksPerMinute;
}
