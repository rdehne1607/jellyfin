using MediaOAuth;

var ct = CancellationToken.None;
foreach (var variant in new[] { "valid", "inactive", "expired", "future", "wrong-client", "wrong-issuer", "wrong-scope", "wrong-resource", "user", "missing", "malformed" })
{
    var accepted = await ServiceOAuth.AcceptAsync("Bearer " + variant, ct);
    var jellyfin = await Jellyfin.Server.Implementations.Security.ServiceOAuth.AuthenticateClientAsync("Bearer " + variant, ct);
    if (jellyfin != (variant == "valid" ? "caller" : null))
        throw new Exception("Unexpected Jellyfin result for " + variant);
    if (accepted != (variant == "valid"))
        throw new Exception("Unexpected validation result for " + variant);
}

foreach (var marker in new[] { "X-Api-Key", "X-MediaBrowser-Token", "Authorization" })
{
    using var request = new HttpRequestMessage(HttpMethod.Get, "https://media.example/api/status");
    request.Headers.Add(marker, marker == "Authorization" ? "Bearer oauth" : "oauth");
    await ServiceOAuth.ApplyAsync(request, ct);
    if (request.Headers.Authorization?.ToString() != "Bearer target-token" ||
        (marker != "Authorization" && request.Headers.Contains(marker)))
        throw new Exception("Credential replacement failed");
}

foreach (var url in new[] { "https://media.example.evil/api", "http://media.example/api", "https://media.example:9999/api" })
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    request.Headers.Add("X-Api-Key", "oauth");
    try
    {
        await ServiceOAuth.ApplyAsync(request, ct);
        throw new Exception("Unexpected destination accepted");
    }
    catch (InvalidOperationException) when (request.Headers.Authorization == null)
    {
    }
}

using var legacy = new HttpRequestMessage(HttpMethod.Get, "http://legacy.example/");
legacy.Headers.Add("X-Api-Key", "existing-key");
await ServiceOAuth.ApplyAsync(legacy, ct);
if (legacy.Headers.GetValues("X-Api-Key").Single() != "existing-key")
    throw new Exception("Legacy key changed");
Console.WriteLine("C# token validation, destination checks, key replacement and legacy key passed");
await new BrowserCheck().RunAsync();
