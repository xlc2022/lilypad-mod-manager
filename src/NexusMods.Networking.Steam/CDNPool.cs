using System.Collections.Concurrent;
using NexusMods.Abstractions.Steam.Values;
using SteamKit2.CDN;

namespace NexusMods.Networking.Steam;

/// <summary>
/// Picks the servers that game data is downloaded from.
/// </summary>
internal class CDNPool
{
    private readonly Func<CancellationToken, Task<IReadOnlyCollection<Server>>> _getServers;
    private readonly Func<AppId, DepotId, string, CancellationToken, Task<(string Token, DateTime Expiration)>> _getAuthToken;

    /// <summary>
    /// CDN servers that we can use to download content.
    /// </summary>
    private ConcurrentQueue<Server> _servers = [];
    private Server? _currentServer = null;
    
    /// <summary>
    /// Cached auth tokens for CDN servers.
    /// </summary>
    private ConcurrentDictionary<(string Host, DepotId DepotId), (string Token, DateTime Expiration)> _authTokens = new();

    public CDNPool(
        Func<CancellationToken, Task<IReadOnlyCollection<Server>>> getServers,
        Func<AppId, DepotId, string, CancellationToken, Task<(string Token, DateTime Expiration)>> getAuthToken)
    {
        _getServers = getServers;
        _getAuthToken = getAuthToken;
    }

    /// <summary>
    /// Runs a download from the current server. When it fails, the next download uses another server and a new auth token.
    /// </summary>
    public async Task<T> Download<T>(AppId appId, DepotId depotId, Func<Server, string?, Task<T>> download, CancellationToken token)
    {
        var server = await GetServer(token);
        try
        {
            var cdnAuthToken = server.Type == "CDN" ? await GetCDNAuthTokenAsync(appId, depotId, server, token) : null;
            // SteamKit's downloads can't be cancelled, so a server that doesn't answer is left behind
            return await download(server, cdnAuthToken).WaitAsync(token);
        }
        catch (Exception)
        {
            Interlocked.CompareExchange(ref _currentServer, null, server);
            _authTokens.TryRemove((server.Host!, depotId), out _);
            throw;
        }
    }

    public void ForgetAuthTokens() => _authTokens.Clear();

    private async ValueTask<Server> GetServer(CancellationToken token)
    {
        if (_servers.IsEmpty)
        {
            var servers = (await _getServers(token))
                .Where(c => c.Type is ("CDN" or "SteamCache"))
                .OrderBy(c => c.Type == "CDN" ? 1 : 0)
                .ThenBy(c => c.WeightedLoad)
                .ToList();
            foreach (var server in servers)
            {
                _servers.Enqueue(server);
            }
        }

        var newServer = _currentServer;
        if (newServer == null)
        {
            if (!_servers.TryDequeue(out newServer))
                throw new Exception("No servers available");
            _currentServer = newServer;
        }
        return newServer;
    }

    /// <summary>
    /// Get a CDN auth token for a given depot on a given server.
    /// </summary>
    private async Task<string> GetCDNAuthTokenAsync(AppId appId, DepotId depotId, Server server, CancellationToken token)
    {
        // Check if we already have an auth token for this server
        if (_authTokens.TryGetValue((server.Host!, depotId), out var known) && known.Expiration > DateTime.UtcNow.AddMinutes(1))
            return known.Token;

        var answer = await _getAuthToken(appId, depotId, server.Host!, token);
        _authTokens[(server.Host!, depotId)] = answer;
        return answer.Token;
    }
}
