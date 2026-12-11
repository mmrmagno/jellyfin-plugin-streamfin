using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Users;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace StreamFin;

// Jellyfin's "Add user" page turns "Enable access to all channels" off, which hides StreamFin's channels whatever
// StreamFin allows. Users allowed here are given those channels, at startup and whenever the settings are saved.
public sealed class ChannelGrants(IUserManager users, ILibraryManager library, ILogger<ChannelGrants> logger) : BackgroundService
{
    private readonly SemaphoreSlim wake = new(0, 1);

    // The user's channel list with ours added, or null when the user already sees them.
    public static Guid[]? With(UserPolicy policy, IReadOnlyCollection<Guid> ours)
    {
        var enabled = policy.EnabledChannels ?? [];
        return policy.EnableAllChannels || ours.All(enabled.Contains) ? null : [.. enabled.Union(ours)];
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Plugin? plugin;
        while ((plugin = Plugin.Instance) is null) await Task.Delay(TimeSpan.FromSeconds(1), stop);
        plugin.ConfigurationChanged += (_, _) => { try { wake.Release(); } catch (SemaphoreFullException) { } };
        while (!stop.IsCancellationRequested)
        {
            await GrantAsync(stop);
            await wake.WaitAsync(stop);
        }
    }

    private async Task GrantAsync(CancellationToken stop)
    {
        if (Plugin.Instance?.Configuration is not { Enabled: true } config) return;
        var ours = ContentAccess.ChannelIds(library);
        foreach (var value in config.AllowedUserIds)
        {
            stop.ThrowIfCancellationRequested();
            if (!Guid.TryParse(value, out var id) || users.GetUserById(id) is not { } user) continue;
            try
            {
                if (users.GetUserDto(user).Policy is not { } policy || With(policy, ours) is not { } channels) continue;
                policy.EnabledChannels = channels;
                await users.UpdatePolicyAsync(id, policy);
                logger.LogInformation("StreamFin gave {User} access to its channels, which Jellyfin's user settings hid", user.Username);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("StreamFin could not give {User} access to its channels ({ErrorType})", user.Username, ex.GetType().Name);
            }
        }
    }
}
