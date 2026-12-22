using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.DvbI.Configuration;
using Jellyfin.Plugin.DvbI.Model;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvbI.Tvheadend;

/// <summary>
/// Finds the TVHeadend services for the broadcast instances of a service list.
/// </summary>
public sealed class BroadcastMatcher
{
    private readonly TvhClient _tvh;
    private readonly ILogger<BroadcastMatcher> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="BroadcastMatcher"/> class.
    /// </summary>
    /// <param name="tvh">TVHeadend client.</param>
    /// <param name="logger">Logger.</param>
    public BroadcastMatcher(TvhClient tvh, ILogger<BroadcastMatcher> logger)
    {
        _tvh = tvh;
        _logger = logger;
    }

    /// <summary>
    /// Builds the resolver that maps broadcast instances to TVHeadend services, or null if broadcast is off
    /// or no TVHeadend services are known (the channels then use their internet streams). The result is not
    /// complete if TVHeadend did not answer; the channels should then be loaded again soon.
    /// </summary>
    /// <param name="list">Service list.</param>
    /// <param name="forceRefresh">Read the TVHeadend services again.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The resolver and whether the result is complete.</returns>
    internal async Task<(Func<DvbIService, ServiceInstance, TvhService?>? Resolver, bool Complete)> ResolveAsync(ServiceList list, bool forceRefresh, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var settings = TvhSettings.From(config);
        if (!config.PreferBroadcast || settings is null)
        {
            return (null, true);
        }

        if (settings.PasswordUnreadable)
        {
            _logger.LogWarning("The stored TVHeadend password cannot be decrypted (key file missing or replaced); enter it again on the DVB-I plugin page. Using internet streams only");
            return (null, true);
        }

        var (services, isCurrent) = await _tvh.GetServicesOrLastKnownAsync(settings, forceRefresh, cancellationToken).ConfigureAwait(false);
        if (services is null)
        {
            return (null, false);
        }

        var matches = new List<(DvbIService Service, TvhMatch Match)>();
        foreach (var service in list.Services)
        {
            foreach (var instance in service.Instances)
            {
                if (TvhMatcher.Match(service, instance, services, config.TvheadendAllowEncrypted) is { } match)
                {
                    matches.Add((service, match));
                    if (match.Reason == TvhMatcher.NameMismatch)
                    {
                        _logger.LogWarning(
                            "DVB-I service {Service} {Delivery} {Triplet} is \"{TvhName}\" in TVHeadend; names differ, using internet streams",
                            service.Name,
                            instance.Delivery,
                            TvhMatcher.Triplet(instance),
                            match.Service?.Name);
                    }
                }
            }
        }

        var usable = matches.Where(m => m.Match.Usable).ToDictionary(m => m.Match.Instance, m => m.Match.Service!);
        _logger.LogInformation("TVHeadend: {Usable} DVB-I broadcast instances usable, {Conflicts} name conflicts", usable.Count, matches.Count(m => m.Match.Reason == TvhMatcher.NameMismatch));
        return ((_, instance) => usable.GetValueOrDefault(instance), isCurrent);
    }
}
