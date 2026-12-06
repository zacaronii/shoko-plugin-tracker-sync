// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shoko.Abstractions.User;
using Shoko.Abstractions.User.Services;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// "Sync my history", for the signed-in Shoko user (Shoko's API key header),
/// or for another user when an admin names one with <c>?userID=</c>. The
/// preview and the send run in the background; poll the GET for where they
/// are.
/// </summary>
[ApiController]
[Authorize]
[Route("api/plugin/tracker-sync/connect/{tracker}/history")]
public class HistoryController(HistorySync history, IUserService users) : ControllerBase
{
    /// <summary>Where the user's history sync for a tracker is, with the preview or the report.</summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    /// <param name="userID">Another Shoko user, for an admin.</param>
    [HttpGet]
    public ActionResult<HistoryReport> Get([FromRoute] string tracker, [FromQuery] int? userID = null)
        => Act(userID, user => history.Get(user, tracker), StatusCodes.Status200OK);

    /// <summary>Starts a preview (a dry run): lists what would be sent, sends nothing.</summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    /// <param name="userID">Another Shoko user, for an admin.</param>
    [HttpPost("preview")]
    public ActionResult<HistoryReport> Preview([FromRoute] string tracker, [FromQuery] int? userID = null)
        => Act(userID, user => history.StartPreview(user, tracker), StatusCodes.Status202Accepted);

    /// <summary>Sends the last preview's updates. Refused while the tracker's dry run is on.</summary>
    /// <param name="tracker"><c>anilist</c> or <c>mal</c>.</param>
    /// <param name="userID">Another Shoko user, for an admin.</param>
    [HttpPost("send")]
    public ActionResult<HistoryReport> Send([FromRoute] string tracker, [FromQuery] int? userID = null)
        => Act(userID, user => history.StartSend(user, tracker), StatusCodes.Status202Accepted);

    private ActionResult<HistoryReport> Act(int? userID, System.Func<IUser, HistoryReport> act, int status)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) || id <= 0 || users.GetUserByID(id) is not { } me)
            return Unauthorized();
        var user = me;
        if (userID is { } other && other != me.LocalID)
        {
            if (!me.IsAdmin)
                return Forbid();
            if (users.GetUserByID(other) is not { } named)
                return NotFound(new ConnectError($"No Shoko user {other}."));
            user = named;
        }

        try
        {
            return new ObjectResult(act(user)) { StatusCode = status };
        }
        catch (ConnectException ex)
        {
            return BadRequest(new ConnectError(ex.Message));
        }
    }
}
