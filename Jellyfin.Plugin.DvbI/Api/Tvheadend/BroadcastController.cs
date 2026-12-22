using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Tvheadend;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.DvbI.Api.Tvheadend;

/// <summary>
/// Redirects ffmpeg to TVHeadend streams. Anonymous because ffmpeg has no Jellyfin session; the random token
/// is the access control (see <see cref="TvhStreamRedirector"/>).
/// </summary>
[ApiController]
[Route("DvbI/Broadcast")]
[AllowAnonymous]
public class BroadcastController : ControllerBase
{
    private readonly TvhStreamRedirector _redirector;

    /// <summary>
    /// Initializes a new instance of the <see cref="BroadcastController"/> class.
    /// </summary>
    /// <param name="redirector">Stream redirector.</param>
    public BroadcastController(TvhStreamRedirector redirector)
    {
        _redirector = redirector;
    }

    /// <summary>
    /// Redirects to the TVHeadend stream with a new ticket.
    /// </summary>
    /// <param name="token">Stream token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A redirect.</returns>
    [HttpGet("{token}")]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult> GetStream([FromRoute] string token, CancellationToken cancellationToken)
    {
        try
        {
            var url = await _redirector.GetStreamUrlAsync(token, cancellationToken).ConfigureAwait(false);
            return url is null ? NotFound() : Redirect(url.AbsoluteUri);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway);
        }
    }
}
