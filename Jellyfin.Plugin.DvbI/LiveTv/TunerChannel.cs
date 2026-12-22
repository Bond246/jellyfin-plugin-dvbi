using Jellyfin.Plugin.DvbI.Model;
using Jellyfin.Plugin.DvbI.ServiceLists;
using MediaBrowser.Controller.LiveTv;

namespace Jellyfin.Plugin.DvbI.LiveTv;

/// <summary>
/// A channel of a DVB-I tuner.
/// </summary>
/// <param name="Lineup">Line-up entry with the playable instances.</param>
/// <param name="Info">Jellyfin channel.</param>
/// <param name="List">Service list the channel comes from.</param>
internal sealed record TunerChannel(LineupChannel Lineup, ChannelInfo Info, ServiceList List);
