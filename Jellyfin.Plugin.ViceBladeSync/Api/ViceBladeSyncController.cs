using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ViceBladeSync.Sync;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ViceBladeSync.Api;

/// <summary>
/// Exposes the household-accessible Quick-Sync web portal (<c>/ViceBladeSync/QuickSync</c>)
/// and authenticated REST endpoints for managing ViceBladeSync watch rooms.
/// </summary>
[ApiController]
[Route("ViceBladeSync")]
public sealed class ViceBladeSyncController : ControllerBase
{
    private const string QuickSyncResourceSuffix = ".Web.quickSync.html";
    private readonly SyncGroupManager _syncGroupManager;

    public ViceBladeSyncController(SyncGroupManager syncGroupManager)
    {
        _syncGroupManager = syncGroupManager;
    }

    /// <summary>
    /// Serves the mobile-friendly Household Quick-Sync portal usable by any logged-in Jellyfin user.
    /// </summary>
    [HttpGet("QuickSync")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Text.Html)]
    public ActionResult GetQuickSyncPortal()
    {
        if (Response?.Headers is not null)
        {
            Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            Response.Headers.Pragma = "no-cache";
        }

        var asm = typeof(ViceBladeSyncController).Assembly;
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (name.EndsWith(QuickSyncResourceSuffix, StringComparison.OrdinalIgnoreCase))
            {
                using var stream = asm.GetManifestResourceStream(name);
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream);
                    return Content(reader.ReadToEnd(), "text/html; charset=utf-8");
                }
            }
        }

        return NotFound("ViceBladeSync QuickSync UI resource not found.");
    }

    /// <summary>
    /// Returns live active sync groups and remote-controllable client sessions.
    /// </summary>
    [HttpGet("Status")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult GetStatus()
    {
        return Ok(_syncGroupManager.GetStatusDto(DateTimeOffset.UtcNow));
    }

    /// <summary>
    /// Launches synchronized playback across two or more selected sessions with Barrier Start.
    /// </summary>
    [HttpPost("Launch")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> LaunchTogether(
        [FromBody] LaunchTogetherRequest request,
        CancellationToken cancellationToken)
    {
        if (request.ItemId == Guid.Empty || request.SessionIds is null || request.SessionIds.Count == 0)
        {
            return BadRequest("ItemId and at least one SessionId are required.");
        }

        var groupId = await _syncGroupManager.LaunchTogetherAsync(
            request.ItemId,
            request.SessionIds,
            request.StartPositionTicks ?? 0L,
            cancellationToken).ConfigureAwait(false);

        return Ok(new { groupId });
    }

    /// <summary>
    /// Joins an active controllable session into an existing sync group.
    /// </summary>
    [HttpPost("Join")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> JoinGroup(
        [FromBody] JoinGroupRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.GroupId) || string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest("GroupId and SessionId are required.");
        }

        await _syncGroupManager.JoinExistingGroupAsync(request.GroupId, request.SessionId, cancellationToken).ConfigureAwait(false);
        return Ok(new { joined = true });
    }

    /// <summary>
    /// Detaches a session from its active sync group and snoozes Auto-Sync on that session.
    /// </summary>
    [HttpPost("Leave")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> LeaveGroup(
        [FromBody] SessionActionRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest("SessionId is required.");
        }

        await _syncGroupManager.LeaveGroupAndSnoozeAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
        return Ok(new { left = true });
    }

    /// <summary>
    /// Clears an active Auto-Sync snooze on a session.
    /// </summary>
    [HttpPost("ClearSnooze")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult ClearSnooze([FromBody] SessionActionRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            return BadRequest("SessionId is required.");
        }

        _syncGroupManager.ClearSnooze(request.SessionId);
        return Ok(new { cleared = true });
    }

    /// <summary>
    /// Applies a room-wide transport action (Pause, Resume, Seek, or Barrier Re-Sync) to an active sync group.
    /// </summary>
    [HttpPost("ControlGroup")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult> ControlGroup(
        [FromBody] ControlGroupRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.GroupId) || string.IsNullOrWhiteSpace(request.Command))
        {
            return BadRequest("GroupId and Command are required.");
        }

        GroupControlCommand parsedCommand;
        switch (request.Command.Trim().ToLowerInvariant())
        {
            case "pause":
                parsedCommand = GroupControlCommand.Pause;
                break;
            case "resume":
            case "unpause":
            case "play":
                parsedCommand = GroupControlCommand.Resume;
                break;
            case "seek":
                parsedCommand = GroupControlCommand.Seek;
                break;
            case "resync":
            case "align":
            case "barrier":
                parsedCommand = GroupControlCommand.ReSync;
                break;
            default:
                return BadRequest($"Unsupported room command '{request.Command}'. Expected Pause, Resume, Seek, or ReSync.");
        }

        long? deltaTicks = request.DeltaSeconds.HasValue
            ? (long)Math.Round(request.DeltaSeconds.Value * TimeSpan.TicksPerSecond)
            : null;

        try
        {
            var targetTicks = await _syncGroupManager.ControlGroupAsync(
                request.GroupId,
                parsedCommand,
                request.PositionTicks,
                deltaTicks,
                cancellationToken).ConfigureAwait(false);

            return Ok(new
            {
                ok = true,
                command = parsedCommand.ToString(),
                targetPositionTicks = targetTicks,
            });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(ex.Message);
        }
    }
}

public sealed class LaunchTogetherRequest
{
    public Guid ItemId { get; set; }

    public List<string> SessionIds { get; set; } = new();

    public long? StartPositionTicks { get; set; }
}

public sealed class JoinGroupRequest
{
    public string GroupId { get; set; } = string.Empty;

    public string SessionId { get; set; } = string.Empty;
}

public sealed class SessionActionRequest
{
    public string SessionId { get; set; } = string.Empty;
}

public sealed class ControlGroupRequest
{
    public string GroupId { get; set; } = string.Empty;

    public string Command { get; set; } = string.Empty;

    public long? PositionTicks { get; set; }

    public double? DeltaSeconds { get; set; }
}
