using System.Collections.Generic;

namespace Jellyfin.Plugin.DvbI.Tvheadend;

/// <summary>
/// Services of the last successful TVHeadend request, stored for times when TVHeadend is not available.
/// </summary>
/// <param name="BaseUrl">TVHeadend address the services belong to.</param>
/// <param name="Services">The services.</param>
internal sealed record TvhLastKnownServices(string BaseUrl, List<TvhService> Services);
