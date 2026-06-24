using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.Attributes;
using Jellyfin.Api.Extensions;
using Jellyfin.Api.Helpers;
using Jellyfin.Api.ModelBinders;
using Jellyfin.Api.Models;
using Jellyfin.Extensions;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Api.Controllers;

/// <summary>
/// The videos controller.
/// </summary>
public class VideosController : BaseJellyfinApiController
{
    private const string PreparedDownloadsFolderName = "prepared-downloads";
    private const string PreparedManifestFileName = "manifest.json";
    private const string PreparedDefaultDeviceId = "prepared-download";
    private const string PreparedStatusPreparing = "Preparing";
    private const string PreparedStatusReady = "Ready";
    private const string PreparedStatusFailed = "Failed";

    private static readonly TimeSpan PreparedReadyTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan PreparedFailedTtl = TimeSpan.FromHours(2);
    private static readonly object PreparedDownloadSyncRoot = new();
    private static readonly Dictionary<string, Task> PreparedDownloadTasks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions PreparedManifestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = true
    };

    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IServerConfigurationManager _serverConfigurationManager;
    private readonly IMediaEncoder _mediaEncoder;
    private readonly ITranscodeManager _transcodeManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly EncodingHelper _encodingHelper;

    private readonly TranscodingJobType _transcodingJobType = TranscodingJobType.Progressive;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideosController"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    /// <param name="dtoService">Instance of the <see cref="IDtoService"/> interface.</param>
    /// <param name="mediaSourceManager">Instance of the <see cref="IMediaSourceManager"/> interface.</param>
    /// <param name="serverConfigurationManager">Instance of the <see cref="IServerConfigurationManager"/> interface.</param>
    /// <param name="mediaEncoder">Instance of the <see cref="IMediaEncoder"/> interface.</param>
    /// <param name="transcodeManager">Instance of the <see cref="ITranscodeManager"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="encodingHelper">Instance of <see cref="EncodingHelper"/>.</param>
    public VideosController(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService,
        IMediaSourceManager mediaSourceManager,
        IServerConfigurationManager serverConfigurationManager,
        IMediaEncoder mediaEncoder,
        ITranscodeManager transcodeManager,
        IHttpClientFactory httpClientFactory,
        EncodingHelper encodingHelper)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
        _mediaSourceManager = mediaSourceManager;
        _serverConfigurationManager = serverConfigurationManager;
        _mediaEncoder = mediaEncoder;
        _transcodeManager = transcodeManager;
        _httpClientFactory = httpClientFactory;
        _encodingHelper = encodingHelper;
    }

    /// <summary>
    /// Gets additional parts for a video.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="userId">Optional. Filter by user id, and attach user data.</param>
    /// <response code="200">Additional parts returned.</response>
    /// <returns>A <see cref="QueryResult{BaseItemDto}"/> with the parts.</returns>
    [HttpGet("{itemId}/AdditionalParts")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<QueryResult<BaseItemDto>> GetAdditionalPart([FromRoute, Required] Guid itemId, [FromQuery] Guid? userId)
    {
        userId = RequestHelpers.GetUserId(User, userId);
        var user = userId.IsNullOrEmpty()
            ? null
            : _userManager.GetUserById(userId.Value);

        var item = itemId.IsEmpty()
            ? (userId.IsNullOrEmpty()
                ? _libraryManager.RootFolder
                : _libraryManager.GetUserRootFolder())
            : _libraryManager.GetItemById<BaseItem>(itemId, user);
        if (item is null)
        {
            return NotFound();
        }

        var dtoOptions = new DtoOptions();
        dtoOptions = dtoOptions.AddClientFields(User);

        BaseItemDto[] items;
        if (item is Video video)
        {
            items = video.GetAdditionalParts()
                .Select(i => _dtoService.GetBaseItemDto(i, dtoOptions, user, video))
                .ToArray();
        }
        else
        {
            items = Array.Empty<BaseItemDto>();
        }

        var result = new QueryResult<BaseItemDto>(items);
        return result;
    }

    /// <summary>
    /// Removes alternate video sources.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <response code="204">Alternate sources deleted.</response>
    /// <response code="404">Video not found.</response>
    /// <returns>A <see cref="NoContentResult"/> indicating success, or a <see cref="NotFoundResult"/> if the video doesn't exist.</returns>
    [HttpDelete("{itemId}/AlternateSources")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteAlternateSources([FromRoute, Required] Guid itemId)
    {
        var item = _libraryManager.GetItemById<Video>(itemId, User.GetUserId());
        if (item is null)
        {
            return NotFound();
        }

        if (item.LinkedAlternateVersions.Length == 0)
        {
            item = _libraryManager.GetItemById<Video>(Guid.Parse(item.PrimaryVersionId));
        }

        if (item is null)
        {
            return NotFound();
        }

        foreach (var link in item.GetLinkedAlternateVersions())
        {
            link.SetPrimaryVersionId(null);
            link.LinkedAlternateVersions = Array.Empty<LinkedChild>();

            await link.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        }

        item.LinkedAlternateVersions = Array.Empty<LinkedChild>();
        item.SetPrimaryVersionId(null);
        await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);

        return NoContent();
    }

    /// <summary>
    /// Merges videos into a single record.
    /// </summary>
    /// <param name="ids">Item id list. This allows multiple, comma delimited.</param>
    /// <response code="204">Videos merged.</response>
    /// <response code="400">Supply at least 2 video ids.</response>
    /// <returns>A <see cref="NoContentResult"/> indicating success, or a <see cref="BadRequestResult"/> if less than two ids were supplied.</returns>
    [HttpPost("MergeVersions")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> MergeVersions([FromQuery, Required, ModelBinder(typeof(CommaDelimitedCollectionModelBinder))] Guid[] ids)
    {
        var userId = User.GetUserId();
        var items = ids
            .Select(i => _libraryManager.GetItemById<BaseItem>(i, userId))
            .OfType<Video>()
            .OrderBy(i => i.Id)
            .ToList();

        if (items.Count < 2)
        {
            return BadRequest("Please supply at least two videos to merge.");
        }

        var primaryVersion = items.FirstOrDefault(i => i.MediaSourceCount > 1 && string.IsNullOrEmpty(i.PrimaryVersionId));
        if (primaryVersion is null)
        {
            primaryVersion = items
                .OrderBy(i =>
                {
                    if (i.Video3DFormat.HasValue || i.VideoType != VideoType.VideoFile)
                    {
                        return 1;
                    }

                    return 0;
                })
                .ThenByDescending(i => i.GetDefaultVideoStream()?.Width ?? 0)
                .First();
        }

        var alternateVersionsOfPrimary = primaryVersion.LinkedAlternateVersions.ToList();

        foreach (var item in items.Where(i => !i.Id.Equals(primaryVersion.Id)))
        {
            item.SetPrimaryVersionId(primaryVersion.Id.ToString("N", CultureInfo.InvariantCulture));

            await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);

            if (!alternateVersionsOfPrimary.Any(i => string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)))
            {
                alternateVersionsOfPrimary.Add(new LinkedChild
                {
                    Path = item.Path,
                    ItemId = item.Id
                });
            }

            foreach (var linkedItem in item.LinkedAlternateVersions)
            {
                if (!alternateVersionsOfPrimary.Any(i => string.Equals(i.Path, linkedItem.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    alternateVersionsOfPrimary.Add(linkedItem);
                }
            }

            if (item.LinkedAlternateVersions.Length > 0)
            {
                item.LinkedAlternateVersions = Array.Empty<LinkedChild>();
                await item.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
            }
        }

        primaryVersion.LinkedAlternateVersions = alternateVersionsOfPrimary.ToArray();
        await primaryVersion.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>
    /// Prepares a stable transcoded file for resumable video download.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <response code="200">Prepared download status returned.</response>
    /// <response code="202">Prepared download is being created.</response>
    /// <returns>The prepared download status.</returns>
    [HttpPost("{itemId}/PreparedDownload")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<PreparedVideoDownloadInfoDto>> PrepareVideoDownload([FromRoute, Required] Guid itemId)
    {
        await CleanupPreparedVideoDownloadsAsync(DateTime.UtcNow).ConfigureAwait(false);

        var userId = User.GetUserId();
        var artifactId = BuildPreparedArtifactId(itemId, userId, Request.Query);
        var artifactDirectory = GetPreparedArtifactDirectory(artifactId);
        var manifestPath = Path.Combine(artifactDirectory, PreparedManifestFileName);

        var manifest = await ReadPreparedManifestAsync(manifestPath).ConfigureAwait(false);
        if (manifest is not null && (!manifest.ItemId.Equals(itemId) || !manifest.UserId.Equals(userId)))
        {
            return NotFound();
        }

        if (manifest is not null && string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase))
        {
            if (System.IO.File.Exists(manifest.OutputPath))
            {
                await TouchPreparedManifestAsync(manifest).ConfigureAwait(false);
                return ToPreparedDownloadDto(manifest);
            }

            DeletePreparedArtifactDirectory(artifactDirectory);
            manifest = null;
        }

        if (manifest is not null && string.Equals(manifest.Status, PreparedStatusPreparing, StringComparison.OrdinalIgnoreCase))
        {
            if (IsPreparedTaskActive(artifactId))
            {
                return Accepted(ToPreparedDownloadDto(manifest));
            }

            DeletePreparedArtifactDirectory(artifactDirectory);
            manifest = null;
        }

        if (manifest is not null && string.Equals(manifest.Status, PreparedStatusFailed, StringComparison.OrdinalIgnoreCase))
        {
            DeletePreparedArtifactDirectory(artifactDirectory);
            manifest = null;
        }

        Directory.CreateDirectory(artifactDirectory);

        var streamingRequest = BuildPreparedVideoRequest(itemId, artifactId);
        var state = await StreamingHelpers.GetStreamingState(
                streamingRequest,
                HttpContext,
                _mediaSourceManager,
                _userManager,
                _libraryManager,
                _serverConfigurationManager,
                _mediaEncoder,
                _encodingHelper,
                _transcodeManager,
                _transcodingJobType,
                HttpContext.RequestAborted)
            .ConfigureAwait(false);

        var outputPath = Path.Combine(artifactDirectory, "media." + state.OutputContainer);
        state.OutputFilePath = outputPath;

        manifest = new PreparedVideoDownloadManifest
        {
            ArtifactId = artifactId,
            ItemId = itemId,
            UserId = userId,
            Status = PreparedStatusPreparing,
            OutputPath = outputPath,
            ContentType = state.GetMimeType(outputPath),
            CreatedAtUtc = DateTime.UtcNow,
            LastAccessUtc = DateTime.UtcNow,
            ExpiresAtUtc = DateTime.UtcNow.Add(PreparedReadyTtl),
            StatusUrl = GetPreparedStatusUrl(itemId, artifactId),
            DownloadUrl = GetPreparedFileUrl(itemId, artifactId)
        };

        try
        {
            await WritePreparedManifestAsync(manifest).ConfigureAwait(false);
            StartPreparedVideoDownloadTask(artifactId, manifest, state);
        }
        catch
        {
            state.Dispose();
            throw;
        }

        return Accepted(ToPreparedDownloadDto(manifest));
    }

    /// <summary>
    /// Gets prepared video download status.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="artifactId">The prepared artifact id.</param>
    /// <response code="200">Prepared download status returned.</response>
    /// <response code="404">Prepared download not found.</response>
    /// <returns>The prepared download status.</returns>
    [HttpGet("{itemId}/PreparedDownload/{artifactId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PreparedVideoDownloadInfoDto>> GetPreparedVideoDownloadStatus(
        [FromRoute, Required] Guid itemId,
        [FromRoute, Required] string artifactId)
    {
        if (!IsValidPreparedArtifactId(artifactId))
        {
            return NotFound();
        }

        await CleanupPreparedVideoDownloadsAsync(DateTime.UtcNow).ConfigureAwait(false);

        var manifest = await ReadPreparedManifestAsync(GetPreparedManifestPath(artifactId)).ConfigureAwait(false);
        if (manifest is null || !manifest.ItemId.Equals(itemId) || !manifest.UserId.Equals(User.GetUserId()))
        {
            return NotFound();
        }

        if (string.Equals(manifest.Status, PreparedStatusPreparing, StringComparison.OrdinalIgnoreCase)
            && !IsPreparedTaskActive(artifactId))
        {
            var now = DateTime.UtcNow;
            manifest.Status = PreparedStatusFailed;
            manifest.Error = "Prepared download was interrupted before completion.";
            manifest.Length = null;
            manifest.LastAccessUtc = now;
            manifest.ExpiresAtUtc = now.Add(PreparedFailedTtl);
            await WritePreparedManifestAsync(manifest).ConfigureAwait(false);
            return ToPreparedDownloadDto(manifest);
        }

        await TouchPreparedManifestAsync(manifest).ConfigureAwait(false);
        return ToPreparedDownloadDto(manifest);
    }

    /// <summary>
    /// Gets a prepared video download file.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="artifactId">The prepared artifact id.</param>
    /// <response code="200">Prepared video file returned.</response>
    /// <response code="404">Prepared video file not found.</response>
    /// <response code="409">Prepared video file is not ready.</response>
    /// <returns>A <see cref="FileResult"/> containing the prepared video file.</returns>
    [HttpGet("{itemId}/PreparedDownload/{artifactId}/File")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesVideoFile]
    public async Task<ActionResult> GetPreparedVideoDownloadFile(
        [FromRoute, Required] Guid itemId,
        [FromRoute, Required] string artifactId)
    {
        if (!IsValidPreparedArtifactId(artifactId))
        {
            return NotFound();
        }

        var manifest = await ReadPreparedManifestAsync(GetPreparedManifestPath(artifactId)).ConfigureAwait(false);
        if (manifest is null || !manifest.ItemId.Equals(itemId) || !manifest.UserId.Equals(User.GetUserId()))
        {
            return NotFound();
        }

        if (!string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(ToPreparedDownloadDto(manifest));
        }

        if (!System.IO.File.Exists(manifest.OutputPath))
        {
            return NotFound();
        }

        await TouchPreparedManifestAsync(manifest).ConfigureAwait(false);

        return new PhysicalFileResult(manifest.OutputPath, manifest.ContentType)
        {
            EnableRangeProcessing = true,
            FileDownloadName = Path.GetFileName(manifest.OutputPath)
        };
    }

    /// <summary>
    /// Gets a video stream.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="container">The video container. Possible values are: ts, webm, asf, wmv, ogv, mp4, m4v, mkv, mpeg, mpg, avi, 3gp, wmv, wtv, m2ts, mov, iso, flv. </param>
    /// <param name="static">Optional. If true, the original file will be streamed statically without any encoding. Use either no url extension or the original file extension. true/false.</param>
    /// <param name="params">The streaming parameters.</param>
    /// <param name="tag">The tag.</param>
    /// <param name="deviceProfileId">Optional. The dlna device profile id to utilize.</param>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="segmentContainer">The segment container.</param>
    /// <param name="segmentLength">The segment length.</param>
    /// <param name="minSegments">The minimum number of segments.</param>
    /// <param name="mediaSourceId">The media version id, if playing an alternate version.</param>
    /// <param name="deviceId">The device id of the client requesting. Used to stop encoding processes when needed.</param>
    /// <param name="audioCodec">Optional. Specify an audio codec to encode to, e.g. mp3. If omitted the server will auto-select using the url's extension.</param>
    /// <param name="enableAutoStreamCopy">Whether or not to allow automatic stream copy if requested values match the original source. Defaults to true.</param>
    /// <param name="allowVideoStreamCopy">Whether or not to allow copying of the video stream url.</param>
    /// <param name="allowAudioStreamCopy">Whether or not to allow copying of the audio stream url.</param>
    /// <param name="breakOnNonKeyFrames">Optional. Whether to break on non key frames.</param>
    /// <param name="audioSampleRate">Optional. Specify a specific audio sample rate, e.g. 44100.</param>
    /// <param name="maxAudioBitDepth">Optional. The maximum audio bit depth.</param>
    /// <param name="audioBitRate">Optional. Specify an audio bitrate to encode to, e.g. 128000. If omitted this will be left to encoder defaults.</param>
    /// <param name="audioChannels">Optional. Specify a specific number of audio channels to encode to, e.g. 2.</param>
    /// <param name="maxAudioChannels">Optional. Specify a maximum number of audio channels to encode to, e.g. 2.</param>
    /// <param name="profile">Optional. Specify a specific an encoder profile (varies by encoder), e.g. main, baseline, high.</param>
    /// <param name="level">Optional. Specify a level for the encoder profile (varies by encoder), e.g. 3, 3.1.</param>
    /// <param name="framerate">Optional. A specific video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="maxFramerate">Optional. A specific maximum video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="copyTimestamps">Whether or not to copy timestamps when transcoding with an offset. Defaults to false.</param>
    /// <param name="startTimeTicks">Optional. Specify a starting offset, in ticks. 1 tick = 10000 ms.</param>
    /// <param name="width">Optional. The fixed horizontal resolution of the encoded video.</param>
    /// <param name="height">Optional. The fixed vertical resolution of the encoded video.</param>
    /// <param name="maxWidth">Optional. The maximum horizontal resolution of the encoded video.</param>
    /// <param name="maxHeight">Optional. The maximum vertical resolution of the encoded video.</param>
    /// <param name="videoBitRate">Optional. Specify a video bitrate to encode to, e.g. 500000. If omitted this will be left to encoder defaults.</param>
    /// <param name="subtitleStreamIndex">Optional. The index of the subtitle stream to use. If omitted no subtitles will be used.</param>
    /// <param name="subtitleMethod">Optional. Specify the subtitle delivery method.</param>
    /// <param name="maxRefFrames">Optional.</param>
    /// <param name="maxVideoBitDepth">Optional. The maximum video bit depth.</param>
    /// <param name="requireAvc">Optional. Whether to require avc.</param>
    /// <param name="deInterlace">Optional. Whether to deinterlace the video.</param>
    /// <param name="requireNonAnamorphic">Optional. Whether to require a non anamorphic stream.</param>
    /// <param name="transcodingMaxAudioChannels">Optional. The maximum number of audio channels to transcode.</param>
    /// <param name="cpuCoreLimit">Optional. The limit of how many cpu cores to use.</param>
    /// <param name="liveStreamId">The live stream id.</param>
    /// <param name="enableMpegtsM2TsMode">Optional. Whether to enable the MpegtsM2Ts mode.</param>
    /// <param name="videoCodec">Optional. Specify a video codec to encode to, e.g. h264. If omitted the server will auto-select using the url's extension.</param>
    /// <param name="subtitleCodec">Optional. Specify a subtitle codec to encode to.</param>
    /// <param name="transcodeReasons">Optional. The transcoding reason.</param>
    /// <param name="audioStreamIndex">Optional. The index of the audio stream to use. If omitted the first audio stream will be used.</param>
    /// <param name="videoStreamIndex">Optional. The index of the video stream to use. If omitted the first video stream will be used.</param>
    /// <param name="context">Optional. The <see cref="EncodingContext"/>.</param>
    /// <param name="streamOptions">Optional. The streaming options.</param>
    /// <param name="enableAudioVbrEncoding">Optional. Whether to enable Audio Encoding.</param>
    /// <response code="200">Video stream returned.</response>
    /// <returns>A <see cref="FileResult"/> containing the audio file.</returns>
    [HttpGet("{itemId}/stream")]
    [HttpHead("{itemId}/stream", Name = "HeadVideoStream")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesVideoFile]
    public async Task<ActionResult> GetVideoStream(
        [FromRoute, Required] Guid itemId,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? container,
        [FromQuery] bool? @static,
        [FromQuery] string? @params,
        [FromQuery] string? tag,
        [FromQuery, ParameterObsolete] string? deviceProfileId,
        [FromQuery] string? playSessionId,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? segmentContainer,
        [FromQuery] int? segmentLength,
        [FromQuery] int? minSegments,
        [FromQuery] string? mediaSourceId,
        [FromQuery] string? deviceId,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? audioCodec,
        [FromQuery] bool? enableAutoStreamCopy,
        [FromQuery] bool? allowVideoStreamCopy,
        [FromQuery] bool? allowAudioStreamCopy,
        [FromQuery] bool? breakOnNonKeyFrames,
        [FromQuery] int? audioSampleRate,
        [FromQuery] int? maxAudioBitDepth,
        [FromQuery] int? audioBitRate,
        [FromQuery] int? audioChannels,
        [FromQuery] int? maxAudioChannels,
        [FromQuery] string? profile,
        [FromQuery] [RegularExpression(EncodingHelper.LevelValidationRegexStr)] string? level,
        [FromQuery] float? framerate,
        [FromQuery] float? maxFramerate,
        [FromQuery] bool? copyTimestamps,
        [FromQuery] long? startTimeTicks,
        [FromQuery] int? width,
        [FromQuery] int? height,
        [FromQuery] int? maxWidth,
        [FromQuery] int? maxHeight,
        [FromQuery] int? videoBitRate,
        [FromQuery] int? subtitleStreamIndex,
        [FromQuery] SubtitleDeliveryMethod? subtitleMethod,
        [FromQuery] int? maxRefFrames,
        [FromQuery] int? maxVideoBitDepth,
        [FromQuery] bool? requireAvc,
        [FromQuery] bool? deInterlace,
        [FromQuery] bool? requireNonAnamorphic,
        [FromQuery] int? transcodingMaxAudioChannels,
        [FromQuery] int? cpuCoreLimit,
        [FromQuery] string? liveStreamId,
        [FromQuery] bool? enableMpegtsM2TsMode,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? videoCodec,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? subtitleCodec,
        [FromQuery] string? transcodeReasons,
        [FromQuery] int? audioStreamIndex,
        [FromQuery] int? videoStreamIndex,
        [FromQuery] EncodingContext? context,
        [FromQuery] Dictionary<string, string> streamOptions,
        [FromQuery] bool enableAudioVbrEncoding = true)
    {
        var isHeadRequest = Request.Method == System.Net.WebRequestMethods.Http.Head;
        // CTS lifecycle is managed internally.
        var cancellationTokenSource = new CancellationTokenSource();
        var streamingRequest = new VideoRequestDto
        {
            Id = itemId,
            Container = container,
            Static = @static ?? false,
            Params = @params,
            Tag = tag,
            PlaySessionId = playSessionId,
            SegmentContainer = segmentContainer,
            SegmentLength = segmentLength,
            MinSegments = minSegments,
            MediaSourceId = mediaSourceId,
            DeviceId = deviceId,
            AudioCodec = audioCodec,
            EnableAutoStreamCopy = enableAutoStreamCopy ?? true,
            AllowAudioStreamCopy = allowAudioStreamCopy ?? true,
            AllowVideoStreamCopy = allowVideoStreamCopy ?? true,
            BreakOnNonKeyFrames = breakOnNonKeyFrames ?? false,
            AudioSampleRate = audioSampleRate,
            MaxAudioChannels = maxAudioChannels,
            AudioBitRate = audioBitRate,
            MaxAudioBitDepth = maxAudioBitDepth,
            AudioChannels = audioChannels,
            Profile = profile,
            Level = level,
            Framerate = framerate,
            MaxFramerate = maxFramerate,
            CopyTimestamps = copyTimestamps ?? false,
            StartTimeTicks = startTimeTicks,
            Width = width,
            Height = height,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            VideoBitRate = videoBitRate,
            SubtitleStreamIndex = subtitleStreamIndex,
            SubtitleMethod = subtitleMethod ?? SubtitleDeliveryMethod.Encode,
            MaxRefFrames = maxRefFrames,
            MaxVideoBitDepth = maxVideoBitDepth,
            RequireAvc = requireAvc ?? false,
            DeInterlace = deInterlace ?? false,
            RequireNonAnamorphic = requireNonAnamorphic ?? false,
            TranscodingMaxAudioChannels = transcodingMaxAudioChannels,
            CpuCoreLimit = cpuCoreLimit,
            LiveStreamId = liveStreamId,
            EnableMpegtsM2TsMode = enableMpegtsM2TsMode ?? false,
            VideoCodec = videoCodec,
            SubtitleCodec = subtitleCodec,
            TranscodeReasons = transcodeReasons,
            AudioStreamIndex = audioStreamIndex,
            VideoStreamIndex = videoStreamIndex,
            Context = context ?? EncodingContext.Streaming,
            StreamOptions = streamOptions,
            EnableAudioVbrEncoding = enableAudioVbrEncoding
        };

        var state = await StreamingHelpers.GetStreamingState(
                streamingRequest,
                HttpContext,
                _mediaSourceManager,
                _userManager,
                _libraryManager,
                _serverConfigurationManager,
                _mediaEncoder,
                _encodingHelper,
                _transcodeManager,
                _transcodingJobType,
                cancellationTokenSource.Token)
            .ConfigureAwait(false);

        if (@static.HasValue && @static.Value && state.DirectStreamProvider is not null)
        {
            var liveStreamInfo = _mediaSourceManager.GetLiveStreamInfo(streamingRequest.LiveStreamId);
            if (liveStreamInfo is null)
            {
                return NotFound();
            }

            var liveStream = new ProgressiveFileStream(liveStreamInfo.GetStream());
            // TODO (moved from MediaBrowser.Api): Don't hardcode contentType
            return File(liveStream, MimeTypes.GetMimeType("file.ts"));
        }

        // Static remote stream
        if (@static.HasValue && @static.Value && state.InputProtocol == MediaProtocol.Http)
        {
            var httpClient = _httpClientFactory.CreateClient(NamedClient.Default);
            return await FileStreamResponseHelpers.GetStaticRemoteStreamResult(state, httpClient, HttpContext).ConfigureAwait(false);
        }

        if (@static.HasValue && @static.Value && state.InputProtocol != MediaProtocol.File)
        {
            return BadRequest($"Input protocol {state.InputProtocol} cannot be streamed statically");
        }

        // Static stream
        if (@static.HasValue && @static.Value && !(state.MediaSource.VideoType == VideoType.BluRay || state.MediaSource.VideoType == VideoType.Dvd))
        {
            var contentType = state.GetMimeType("." + state.OutputContainer, false) ?? state.GetMimeType(state.MediaPath);

            if (state.MediaSource.IsInfiniteStream)
            {
                var liveStream = new ProgressiveFileStream(state.MediaPath, null, _transcodeManager);
                return File(liveStream, contentType);
            }

            return FileStreamResponseHelpers.GetStaticFileResult(
                state.MediaPath,
                contentType);
        }

        // Need to start ffmpeg (because media can't be returned directly)
        var encodingOptions = _serverConfigurationManager.GetEncodingOptions();
        var ffmpegCommandLineArguments = _encodingHelper.GetProgressiveVideoFullCommandLine(state, encodingOptions, EncoderPreset.superfast);
        return await FileStreamResponseHelpers.GetTranscodedFile(
            state,
            isHeadRequest,
            HttpContext,
            _transcodeManager,
            ffmpegCommandLineArguments,
            _transcodingJobType,
            cancellationTokenSource).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets a video stream.
    /// </summary>
    /// <param name="itemId">The item id.</param>
    /// <param name="container">The video container. Possible values are: ts, webm, asf, wmv, ogv, mp4, m4v, mkv, mpeg, mpg, avi, 3gp, wmv, wtv, m2ts, mov, iso, flv. </param>
    /// <param name="static">Optional. If true, the original file will be streamed statically without any encoding. Use either no url extension or the original file extension. true/false.</param>
    /// <param name="params">The streaming parameters.</param>
    /// <param name="tag">The tag.</param>
    /// <param name="deviceProfileId">Optional. The dlna device profile id to utilize.</param>
    /// <param name="playSessionId">The play session id.</param>
    /// <param name="segmentContainer">The segment container.</param>
    /// <param name="segmentLength">The segment length.</param>
    /// <param name="minSegments">The minimum number of segments.</param>
    /// <param name="mediaSourceId">The media version id, if playing an alternate version.</param>
    /// <param name="deviceId">The device id of the client requesting. Used to stop encoding processes when needed.</param>
    /// <param name="audioCodec">Optional. Specify an audio codec to encode to, e.g. mp3. If omitted the server will auto-select using the url's extension.</param>
    /// <param name="enableAutoStreamCopy">Whether or not to allow automatic stream copy if requested values match the original source. Defaults to true.</param>
    /// <param name="allowVideoStreamCopy">Whether or not to allow copying of the video stream url.</param>
    /// <param name="allowAudioStreamCopy">Whether or not to allow copying of the audio stream url.</param>
    /// <param name="breakOnNonKeyFrames">Optional. Whether to break on non key frames.</param>
    /// <param name="audioSampleRate">Optional. Specify a specific audio sample rate, e.g. 44100.</param>
    /// <param name="maxAudioBitDepth">Optional. The maximum audio bit depth.</param>
    /// <param name="audioBitRate">Optional. Specify an audio bitrate to encode to, e.g. 128000. If omitted this will be left to encoder defaults.</param>
    /// <param name="audioChannels">Optional. Specify a specific number of audio channels to encode to, e.g. 2.</param>
    /// <param name="maxAudioChannels">Optional. Specify a maximum number of audio channels to encode to, e.g. 2.</param>
    /// <param name="profile">Optional. Specify a specific an encoder profile (varies by encoder), e.g. main, baseline, high.</param>
    /// <param name="level">Optional. Specify a level for the encoder profile (varies by encoder), e.g. 3, 3.1.</param>
    /// <param name="framerate">Optional. A specific video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="maxFramerate">Optional. A specific maximum video framerate to encode to, e.g. 23.976. Generally this should be omitted unless the device has specific requirements.</param>
    /// <param name="copyTimestamps">Whether or not to copy timestamps when transcoding with an offset. Defaults to false.</param>
    /// <param name="startTimeTicks">Optional. Specify a starting offset, in ticks. 1 tick = 10000 ms.</param>
    /// <param name="width">Optional. The fixed horizontal resolution of the encoded video.</param>
    /// <param name="height">Optional. The fixed vertical resolution of the encoded video.</param>
    /// <param name="maxWidth">Optional. The maximum horizontal resolution of the encoded video.</param>
    /// <param name="maxHeight">Optional. The maximum vertical resolution of the encoded video.</param>
    /// <param name="videoBitRate">Optional. Specify a video bitrate to encode to, e.g. 500000. If omitted this will be left to encoder defaults.</param>
    /// <param name="subtitleStreamIndex">Optional. The index of the subtitle stream to use. If omitted no subtitles will be used.</param>
    /// <param name="subtitleMethod">Optional. Specify the subtitle delivery method.</param>
    /// <param name="maxRefFrames">Optional.</param>
    /// <param name="maxVideoBitDepth">Optional. The maximum video bit depth.</param>
    /// <param name="requireAvc">Optional. Whether to require avc.</param>
    /// <param name="deInterlace">Optional. Whether to deinterlace the video.</param>
    /// <param name="requireNonAnamorphic">Optional. Whether to require a non anamorphic stream.</param>
    /// <param name="transcodingMaxAudioChannels">Optional. The maximum number of audio channels to transcode.</param>
    /// <param name="cpuCoreLimit">Optional. The limit of how many cpu cores to use.</param>
    /// <param name="liveStreamId">The live stream id.</param>
    /// <param name="enableMpegtsM2TsMode">Optional. Whether to enable the MpegtsM2Ts mode.</param>
    /// <param name="videoCodec">Optional. Specify a video codec to encode to, e.g. h264. If omitted the server will auto-select using the url's extension.</param>
    /// <param name="subtitleCodec">Optional. Specify a subtitle codec to encode to.</param>
    /// <param name="transcodeReasons">Optional. The transcoding reason.</param>
    /// <param name="audioStreamIndex">Optional. The index of the audio stream to use. If omitted the first audio stream will be used.</param>
    /// <param name="videoStreamIndex">Optional. The index of the video stream to use. If omitted the first video stream will be used.</param>
    /// <param name="context">Optional. The <see cref="EncodingContext"/>.</param>
    /// <param name="streamOptions">Optional. The streaming options.</param>
    /// <param name="enableAudioVbrEncoding">Optional. Whether to enable Audio Encoding.</param>
    /// <response code="200">Video stream returned.</response>
    /// <returns>A <see cref="FileResult"/> containing the audio file.</returns>
    [HttpGet("{itemId}/stream.{container}")]
    [HttpHead("{itemId}/stream.{container}", Name = "HeadVideoStreamByContainer")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesVideoFile]
    public Task<ActionResult> GetVideoStreamByContainer(
        [FromRoute, Required] Guid itemId,
        [FromRoute, Required] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string container,
        [FromQuery] bool? @static,
        [FromQuery] string? @params,
        [FromQuery] string? tag,
        [FromQuery] string? deviceProfileId,
        [FromQuery] string? playSessionId,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? segmentContainer,
        [FromQuery] int? segmentLength,
        [FromQuery] int? minSegments,
        [FromQuery] string? mediaSourceId,
        [FromQuery] string? deviceId,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? audioCodec,
        [FromQuery] bool? enableAutoStreamCopy,
        [FromQuery] bool? allowVideoStreamCopy,
        [FromQuery] bool? allowAudioStreamCopy,
        [FromQuery] bool? breakOnNonKeyFrames,
        [FromQuery] int? audioSampleRate,
        [FromQuery] int? maxAudioBitDepth,
        [FromQuery] int? audioBitRate,
        [FromQuery] int? audioChannels,
        [FromQuery] int? maxAudioChannels,
        [FromQuery] string? profile,
        [FromQuery] [RegularExpression(EncodingHelper.LevelValidationRegexStr)] string? level,
        [FromQuery] float? framerate,
        [FromQuery] float? maxFramerate,
        [FromQuery] bool? copyTimestamps,
        [FromQuery] long? startTimeTicks,
        [FromQuery] int? width,
        [FromQuery] int? height,
        [FromQuery] int? maxWidth,
        [FromQuery] int? maxHeight,
        [FromQuery] int? videoBitRate,
        [FromQuery] int? subtitleStreamIndex,
        [FromQuery] SubtitleDeliveryMethod? subtitleMethod,
        [FromQuery] int? maxRefFrames,
        [FromQuery] int? maxVideoBitDepth,
        [FromQuery] bool? requireAvc,
        [FromQuery] bool? deInterlace,
        [FromQuery] bool? requireNonAnamorphic,
        [FromQuery] int? transcodingMaxAudioChannels,
        [FromQuery] int? cpuCoreLimit,
        [FromQuery] string? liveStreamId,
        [FromQuery] bool? enableMpegtsM2TsMode,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? videoCodec,
        [FromQuery] [RegularExpression(EncodingHelper.ContainerValidationRegexStr)] string? subtitleCodec,
        [FromQuery] string? transcodeReasons,
        [FromQuery] int? audioStreamIndex,
        [FromQuery] int? videoStreamIndex,
        [FromQuery] EncodingContext? context,
        [FromQuery] Dictionary<string, string> streamOptions,
        [FromQuery] bool enableAudioVbrEncoding = true)
    {
        return GetVideoStream(
            itemId,
            container,
            @static,
            @params,
            tag,
            deviceProfileId,
            playSessionId,
            segmentContainer,
            segmentLength,
            minSegments,
            mediaSourceId,
            deviceId,
            audioCodec,
            enableAutoStreamCopy,
            allowVideoStreamCopy,
            allowAudioStreamCopy,
            breakOnNonKeyFrames,
            audioSampleRate,
            maxAudioBitDepth,
            audioBitRate,
            audioChannels,
            maxAudioChannels,
            profile,
            level,
            framerate,
            maxFramerate,
            copyTimestamps,
            startTimeTicks,
            width,
            height,
            maxWidth,
            maxHeight,
            videoBitRate,
            subtitleStreamIndex,
            subtitleMethod,
            maxRefFrames,
            maxVideoBitDepth,
            requireAvc,
            deInterlace,
            requireNonAnamorphic,
            transcodingMaxAudioChannels,
            cpuCoreLimit,
            liveStreamId,
            enableMpegtsM2TsMode,
            videoCodec,
            subtitleCodec,
            transcodeReasons,
            audioStreamIndex,
            videoStreamIndex,
            context,
            streamOptions,
            enableAudioVbrEncoding);
    }

    private VideoRequestDto BuildPreparedVideoRequest(Guid itemId, string artifactId)
    {
        return new VideoRequestDto
        {
            Id = itemId,
            Container = GetQueryString("container") ?? "mp4",
            Static = false,
            Params = GetQueryString("params"),
            Tag = GetQueryString("tag"),
            PlaySessionId = "prepared-" + artifactId,
            SegmentContainer = GetQueryString("segmentContainer"),
            SegmentLength = GetQueryInt("segmentLength"),
            MinSegments = GetQueryInt("minSegments"),
            MediaSourceId = GetQueryString("mediaSourceId"),
            DeviceId = GetQueryString("deviceId") ?? User.GetDeviceId() ?? PreparedDefaultDeviceId,
            AudioCodec = GetQueryString("audioCodec"),
            EnableAutoStreamCopy = GetQueryBool("enableAutoStreamCopy") ?? true,
            AllowAudioStreamCopy = GetQueryBool("allowAudioStreamCopy") ?? true,
            AllowVideoStreamCopy = GetQueryBool("allowVideoStreamCopy") ?? true,
            BreakOnNonKeyFrames = GetQueryBool("breakOnNonKeyFrames") ?? false,
            AudioSampleRate = GetQueryInt("audioSampleRate"),
            MaxAudioChannels = GetQueryInt("maxAudioChannels"),
            AudioBitRate = GetQueryInt("audioBitRate"),
            MaxAudioBitDepth = GetQueryInt("maxAudioBitDepth"),
            AudioChannels = GetQueryInt("audioChannels"),
            Profile = GetQueryString("profile"),
            Level = GetQueryString("level"),
            Framerate = GetQueryFloat("framerate"),
            MaxFramerate = GetQueryFloat("maxFramerate"),
            CopyTimestamps = GetQueryBool("copyTimestamps") ?? false,
            StartTimeTicks = GetQueryLong("startTimeTicks"),
            Width = GetQueryInt("width"),
            Height = GetQueryInt("height"),
            MaxWidth = GetQueryInt("maxWidth"),
            MaxHeight = GetQueryInt("maxHeight"),
            VideoBitRate = GetQueryInt("videoBitRate"),
            SubtitleStreamIndex = GetQueryInt("subtitleStreamIndex"),
            SubtitleMethod = GetQueryEnum<SubtitleDeliveryMethod>("subtitleMethod") ?? SubtitleDeliveryMethod.Encode,
            MaxRefFrames = GetQueryInt("maxRefFrames"),
            MaxVideoBitDepth = GetQueryInt("maxVideoBitDepth"),
            RequireAvc = GetQueryBool("requireAvc") ?? false,
            DeInterlace = GetQueryBool("deInterlace") ?? false,
            RequireNonAnamorphic = GetQueryBool("requireNonAnamorphic") ?? false,
            TranscodingMaxAudioChannels = GetQueryInt("transcodingMaxAudioChannels"),
            CpuCoreLimit = GetQueryInt("cpuCoreLimit"),
            LiveStreamId = GetQueryString("liveStreamId"),
            EnableMpegtsM2TsMode = GetQueryBool("enableMpegtsM2TsMode") ?? false,
            VideoCodec = GetQueryString("videoCodec"),
            SubtitleCodec = GetQueryString("subtitleCodec"),
            TranscodeReasons = GetQueryString("transcodeReasons"),
            AudioStreamIndex = GetQueryInt("audioStreamIndex"),
            VideoStreamIndex = GetQueryInt("videoStreamIndex"),
            Context = GetQueryEnum<EncodingContext>("context") ?? EncodingContext.Streaming,
            StreamOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            EnableAudioVbrEncoding = GetQueryBool("enableAudioVbrEncoding") ?? true
        };
    }

    private void StartPreparedVideoDownloadTask(string artifactId, PreparedVideoDownloadManifest manifest, StreamState state)
    {
        lock (PreparedDownloadSyncRoot)
        {
            if (PreparedDownloadTasks.ContainsKey(artifactId))
            {
                state.Dispose();
                return;
            }

            var task = Task.Run(() => PrepareVideoDownloadFileAsync(manifest, state));
            PreparedDownloadTasks[artifactId] = task;
            _ = task.ContinueWith(
                _ =>
                {
                    lock (PreparedDownloadSyncRoot)
                    {
                        PreparedDownloadTasks.Remove(artifactId);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task PrepareVideoDownloadFileAsync(PreparedVideoDownloadManifest manifest, StreamState state)
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        try
        {
            var outputDirectory = Path.GetDirectoryName(manifest.OutputPath);
            if (outputDirectory is not null)
            {
                Directory.CreateDirectory(outputDirectory);
            }

            if (System.IO.File.Exists(manifest.OutputPath))
            {
                System.IO.File.Delete(manifest.OutputPath);
            }

            var encodingOptions = _serverConfigurationManager.GetEncodingOptions();
            var ffmpegCommandLineArguments = _encodingHelper.GetProgressiveVideoFullCommandLine(state, encodingOptions, EncoderPreset.superfast);

            using (await _transcodeManager.LockAsync(manifest.OutputPath, cancellationTokenSource.Token).ConfigureAwait(false))
            {
                var job = await _transcodeManager.StartFfMpeg(
                        state,
                        manifest.OutputPath,
                        ffmpegCommandLineArguments,
                        manifest.UserId,
                        _transcodingJobType,
                        cancellationTokenSource)
                    .ConfigureAwait(false);

                while (!job.HasExited)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationTokenSource.Token).ConfigureAwait(false);
                }

                if (job.ExitCode != 0)
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.InvariantCulture, "FFmpeg exited with code {0}", job.ExitCode));
                }
            }

            var fileInfo = new FileInfo(manifest.OutputPath);
            if (!fileInfo.Exists || fileInfo.Length <= 0)
            {
                throw new FileNotFoundException("Prepared video file was not created.", manifest.OutputPath);
            }

            var now = DateTime.UtcNow;
            manifest.Status = PreparedStatusReady;
            manifest.Length = fileInfo.Length;
            manifest.Error = null;
            manifest.LastAccessUtc = now;
            manifest.ExpiresAtUtc = now.Add(PreparedReadyTtl);
            System.IO.File.SetLastWriteTimeUtc(manifest.OutputPath, now);
            await WritePreparedManifestAsync(manifest).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (System.IO.File.Exists(manifest.OutputPath))
            {
                System.IO.File.Delete(manifest.OutputPath);
            }

            var now = DateTime.UtcNow;
            manifest.Status = PreparedStatusFailed;
            manifest.Length = null;
            manifest.Error = ex.Message;
            manifest.LastAccessUtc = now;
            manifest.ExpiresAtUtc = now.Add(PreparedFailedTtl);
            await WritePreparedManifestAsync(manifest).ConfigureAwait(false);
        }
        finally
        {
            await _transcodeManager.KillTranscodingJobs(state.Request.DeviceId, state.Request.PlaySessionId, _ => false).ConfigureAwait(false);
            state.Dispose();
        }
    }

    private async Task CleanupPreparedVideoDownloadsAsync(DateTime now)
    {
        var root = GetPreparedDownloadsRoot();
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            var artifactId = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(artifactId))
            {
                continue;
            }

            if (IsPreparedTaskActive(artifactId))
            {
                continue;
            }

            var manifest = await ReadPreparedManifestAsync(Path.Combine(directory, PreparedManifestFileName)).ConfigureAwait(false);
            if (manifest is null)
            {
                if (Directory.GetLastWriteTimeUtc(directory) < now.Subtract(PreparedFailedTtl))
                {
                    DeletePreparedArtifactDirectory(directory);
                }

                continue;
            }

            if (manifest.ExpiresAtUtc <= now
                || (string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase) && !System.IO.File.Exists(manifest.OutputPath)))
            {
                DeletePreparedArtifactDirectory(directory);
            }
        }
    }

    private PreparedVideoDownloadInfoDto ToPreparedDownloadDto(PreparedVideoDownloadManifest manifest)
    {
        var length = manifest.Length;
        if (string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(manifest.OutputPath))
        {
            length = new FileInfo(manifest.OutputPath).Length;
        }

        return new PreparedVideoDownloadInfoDto
        {
            ArtifactId = manifest.ArtifactId,
            Status = manifest.Status,
            StatusUrl = manifest.StatusUrl,
            DownloadUrl = string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase) ? manifest.DownloadUrl : null,
            ContentType = manifest.ContentType,
            Length = length,
            Error = manifest.Error,
            CreatedAtUtc = manifest.CreatedAtUtc,
            LastAccessUtc = manifest.LastAccessUtc,
            ExpiresAtUtc = manifest.ExpiresAtUtc
        };
    }

    private static bool IsPreparedTaskActive(string artifactId)
    {
        lock (PreparedDownloadSyncRoot)
        {
            return PreparedDownloadTasks.ContainsKey(artifactId);
        }
    }

    private async Task TouchPreparedManifestAsync(PreparedVideoDownloadManifest manifest)
    {
        var now = DateTime.UtcNow;
        manifest.LastAccessUtc = now;
        manifest.ExpiresAtUtc = now.Add(string.Equals(manifest.Status, PreparedStatusFailed, StringComparison.OrdinalIgnoreCase) ? PreparedFailedTtl : PreparedReadyTtl);

        if (string.Equals(manifest.Status, PreparedStatusReady, StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(manifest.OutputPath))
        {
            System.IO.File.SetLastWriteTimeUtc(manifest.OutputPath, now);
            manifest.Length = new FileInfo(manifest.OutputPath).Length;
        }

        await WritePreparedManifestAsync(manifest).ConfigureAwait(false);
    }

    private async Task<PreparedVideoDownloadManifest?> ReadPreparedManifestAsync(string manifestPath)
    {
        if (!System.IO.File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            await using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return await JsonSerializer.DeserializeAsync<PreparedVideoDownloadManifest>(stream, PreparedManifestJsonOptions).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WritePreparedManifestAsync(PreparedVideoDownloadManifest manifest)
    {
        var manifestPath = GetPreparedManifestPath(manifest.ArtifactId);
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await using var stream = new FileStream(manifestPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        await JsonSerializer.SerializeAsync(stream, manifest, PreparedManifestJsonOptions).ConfigureAwait(false);
    }

    private string GetPreparedStatusUrl(Guid itemId, string artifactId)
        => Url.Action(nameof(GetPreparedVideoDownloadStatus), null, new { itemId, artifactId }, Request.Scheme)
           ?? $"{Request.PathBase}/Videos/{itemId:D}/PreparedDownload/{artifactId}";

    private string GetPreparedFileUrl(Guid itemId, string artifactId)
        => Url.Action(nameof(GetPreparedVideoDownloadFile), null, new { itemId, artifactId }, Request.Scheme)
           ?? $"{Request.PathBase}/Videos/{itemId:D}/PreparedDownload/{artifactId}/File";

    private string GetPreparedManifestPath(string artifactId)
        => Path.Combine(GetPreparedArtifactDirectory(artifactId), PreparedManifestFileName);

    private string GetPreparedArtifactDirectory(string artifactId)
        => Path.Combine(GetPreparedDownloadsRoot(), artifactId);

    private string GetPreparedDownloadsRoot()
        => Path.Combine(_serverConfigurationManager.GetTranscodePath(), PreparedDownloadsFolderName);

    private static string BuildPreparedArtifactId(Guid itemId, Guid userId, IQueryCollection query)
    {
        var normalized = new StringBuilder();
        normalized.Append(itemId.ToString("N", CultureInfo.InvariantCulture));
        normalized.Append('|');
        normalized.Append(userId.ToString("N", CultureInfo.InvariantCulture));

        foreach (var parameter in query.OrderBy(i => i.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (IsIgnoredPreparedArtifactQueryKey(parameter.Key))
            {
                continue;
            }

            foreach (var value in parameter.Value.OrderBy(i => i, StringComparer.Ordinal))
            {
                normalized.Append('|');
                normalized.Append(parameter.Key.ToLowerInvariant());
                normalized.Append('=');
                normalized.Append(value);
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToString()));
        return "pd" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private static bool IsIgnoredPreparedArtifactQueryKey(string key)
        => string.Equals(key, "api_key", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "apiKey", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "X-Emby-Token", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "X-Emby-Authorization", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "playSessionId", StringComparison.OrdinalIgnoreCase)
           || string.Equals(key, "deviceId", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidPreparedArtifactId(string artifactId)
    {
        if (artifactId.Length != 34 || !artifactId.StartsWith("pd", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 2; i < artifactId.Length; i++)
        {
            var c = artifactId[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
            {
                return false;
            }
        }

        return true;
    }

    private static void DeletePreparedArtifactDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string? GetQueryString(string name)
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            ? value
            : null;
    }

    private int? GetQueryInt(string name)
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    private long? GetQueryLong(string name)
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    private float? GetQueryFloat(string name)
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            && float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    private bool? GetQueryBool(string name)
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            && bool.TryParse(value, out var parsed)
                ? parsed
                : null;
    }

    private T? GetQueryEnum<T>(string name)
        where T : struct
    {
        return TryGetQueryValue(Request.Query, name, out var value)
            && Enum.TryParse<T>(value, true, out var parsed)
                ? parsed
                : null;
    }

    private static bool TryGetQueryValue(IQueryCollection query, string name, out string? value)
    {
        if (query.TryGetValue(name, out var values) && TryGetFirstQueryValue(values, out value))
        {
            return true;
        }

        foreach (var parameter in query)
        {
            if (string.Equals(parameter.Key, name, StringComparison.OrdinalIgnoreCase)
                && TryGetFirstQueryValue(parameter.Value, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }

    private static bool TryGetFirstQueryValue(StringValues values, out string? value)
    {
        value = values.FirstOrDefault();
        return !string.IsNullOrWhiteSpace(value);
    }

    private sealed class PreparedVideoDownloadManifest
    {
        public string ArtifactId { get; set; } = null!;

        public Guid ItemId { get; set; }

        public Guid UserId { get; set; }

        public string Status { get; set; } = null!;

        public string OutputPath { get; set; } = null!;

        public string ContentType { get; set; } = "application/octet-stream";

        public long? Length { get; set; }

        public string? Error { get; set; }

        public DateTime CreatedAtUtc { get; set; }

        public DateTime LastAccessUtc { get; set; }

        public DateTime ExpiresAtUtc { get; set; }

        public string StatusUrl { get; set; } = null!;

        public string DownloadUrl { get; set; } = null!;
    }
}
