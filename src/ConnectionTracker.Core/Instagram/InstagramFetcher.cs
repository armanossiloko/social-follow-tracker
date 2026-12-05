using Microsoft.Extensions.Logging;

namespace ConnectionTracker.Core.Instagram;

public static class InstagramFetcher
{
    /// <summary>
    /// At most this many people missing since the previous snapshot are looked up one by one. Beyond that, the list
    /// is accepted only if none of the ones looked up turns out to be still there.
    /// </summary>
    public const int MaxRechecks = 30;

    /// <param name="previous">The latest snapshot so far, to sanity-check the new lists against.</param>
    public static async Task<Snapshot> FetchAsync(
        InstagramClient client, Snapshot? previous, ILogger log, CancellationToken ct = default)
    {
        var (followersExpected, followingExpected) = await client.GetProfileCountsAsync(ct);
        var takenAt = DateTimeOffset.UtcNow;
        log.LogInformation("Fetching followers...");
        var followers = await client.GetListAsync(ConnectionList.Followers, ct);
        log.LogInformation("Fetching following...");
        var following = await client.GetListAsync(ConnectionList.Following, ct);

        FetchGuard.Check("followers", followers.Count, followersExpected, previous?.Followers.Count);
        FetchGuard.Check("following", following.Count, followingExpected, previous?.Following.Count);

        if (previous is not null)
        {
            await RecheckMissingAsync(client, ConnectionList.Followers, previous.Followers, followers, log, ct);
            await RecheckMissingAsync(client, ConnectionList.Following, previous.Following, following, log, ct);
        }

        return new Snapshot
        {
            Platform = Platforms.Instagram,
            TakenAt = takenAt,
            Source = SnapshotSource.Fetch,
            FollowersExpected = followersExpected,
            FollowingExpected = followingExpected,
            Followers = followers,
            Following = following,
        };
    }

    /// <summary>
    /// The list endpoint pages by position, so a reorder between page requests can skip someone, who would then show
    /// up as a false unfollow. Looks up everyone who seems to be gone and puts back the ones who are still there.
    /// </summary>
    private static async Task RecheckMissingAsync(
        InstagramClient client, ConnectionList list, List<Person> before, List<Person> now, ILogger log, CancellationToken ct)
    {
        var name = list == ConnectionList.Followers ? "followers" : "following";
        var pks = now.Where(p => p.Pk is not null).Select(p => p.Pk).ToHashSet();
        var usernames = now.Select(p => p.Username).ToHashSet();
        // Match by account id where both sides have one, so a renamed account doesn't count as missing.
        var missing = before.Where(p => p.Pk is not null ? !pks.Contains(p.Pk) : !usernames.Contains(p.Username)).ToList();
        if (missing.Count == 0) return;

        var found = new List<Person>();
        foreach (var person in missing.Take(MaxRechecks))
        {
            var match = (await client.SearchListAsync(list, person.Username, ct)).FirstOrDefault(p =>
                p.Pk is not null && person.Pk is not null ? p.Pk == person.Pk : p.Username == person.Username);
            if (match is not null && usernames.Add(match.Username))
                found.Add(match);
        }

        if (missing.Count > MaxRechecks && found.Count > 0)
            throw new IncompleteFetchException(
                $"{missing.Count} people were missing from {name}, and {found.Count} of the {MaxRechecks} looked up were still there; " +
                "the list came back incomplete, not saving this snapshot.");
        if (found.Count > 0)
            log.LogWarning("{List}: {Found} of {Missing} people missing since the last snapshot were still there (skipped while paging): {Names}",
                name, found.Count, missing.Count, string.Join(", ", found.Select(p => p.Username)));
        if (missing.Count > found.Count)
            log.LogInformation("{List}: {Gone} gone since the last snapshot", name, missing.Count - found.Count);
        now.AddRange(found);
    }
}
