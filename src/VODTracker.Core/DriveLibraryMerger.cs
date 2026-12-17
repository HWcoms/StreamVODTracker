namespace VODTracker.Core;

/// <summary>Applies the current desktop/Drive merge policy to a platform-neutral library snapshot.</summary>
public static class DriveLibraryMerger
{
    public static IReadOnlyList<SavedChannelData> Merge(
        IEnumerable<SavedChannelData> local,
        IEnumerable<SavedChannelData> remote)
    {
        var localByKey = local.ToDictionary(item => GetChannelKey(item.Channel), StringComparer.OrdinalIgnoreCase);
        var remoteByKey = remote.ToDictionary(item => GetChannelKey(item.Channel), StringComparer.OrdinalIgnoreCase);
        var merged = new List<SavedChannelData>();

        foreach (var key in localByKey.Keys.Union(remoteByKey.Keys, StringComparer.OrdinalIgnoreCase))
        {
            localByKey.TryGetValue(key, out var localChannel);
            remoteByKey.TryGetValue(key, out var remoteChannel);
            if (localChannel is null)
            {
                merged.Add(RemoveDeletedMedia(remoteChannel!));
                continue;
            }
            if (remoteChannel is null)
            {
                merged.Add(RemoveDeletedMedia(localChannel));
                continue;
            }

            var preferredChannel = GetChannelLastUpdate(remoteChannel) > GetChannelLastUpdate(localChannel)
                ? remoteChannel.Channel
                : localChannel.Channel;
            var deletedVodIds = (localChannel.DeletedVodIds ?? []).Concat(remoteChannel.DeletedVodIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var removedChannelVodIds = (localChannel.RemovedChannelVodIds ?? []).Concat(remoteChannel.RemovedChannelVodIds ?? [])
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var deletedSet = deletedVodIds.Concat(removedChannelVodIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var media = localChannel.Media.Concat(remoteChannel.Media)
                .GroupBy(item => item.VodId, StringComparer.OrdinalIgnoreCase)
                .Select(MergeMedia)
                .Where(item => !deletedSet.Contains(item.VodId))
                .ToArray();
            merged.Add(new SavedChannelData(preferredChannel, media, deletedVodIds, removedChannelVodIds));
        }

        return merged;
    }

    private static SavedChannelData RemoveDeletedMedia(SavedChannelData channel)
    {
        var deletedVodIds = (channel.DeletedVodIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var removedChannelVodIds = (channel.RemovedChannelVodIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var deletedSet = deletedVodIds.Concat(removedChannelVodIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return channel with
        {
            Media = channel.Media.Where(item => !deletedSet.Contains(item.VodId)).ToArray(),
            DeletedVodIds = deletedVodIds,
            RemovedChannelVodIds = removedChannelVodIds
        };
    }

    public static string GetChannelKey(SavedChannel channel) => GetChannelKey(channel.Platform, channel.ChannelId);

    public static string GetChannelKey(string platform, string channelId) => $"{platform}:{channelId}";

    private static SavedMedia MergeMedia(IEnumerable<SavedMedia> versions)
    {
        var items = versions.ToArray();
        var latest = items.OrderByDescending(item => item.UpdatedAt ?? item.PublishedAt ?? DateTimeOffset.MinValue).First();
        return latest;
    }

    private static DateTimeOffset GetChannelLastUpdate(SavedChannelData channel) =>
        channel.Media.Select(item => item.UpdatedAt ?? item.PublishedAt ?? DateTimeOffset.MinValue)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
}
