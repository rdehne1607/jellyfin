using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Api.OAuth;

namespace Jellyfin.Api.Scim;

/// <summary>Reads a complete, bounded SCIM directory snapshot before any write occurs.</summary>
public sealed class ScimDirectory(ScimOptions options, IHttpClientFactory factory, OAuthService oauth)
{
    private const int MaxRecords = 100000;
    private static readonly JsonSerializerOptions _json = new() { PropertyNameCaseInsensitive = true };

    internal async Task<(List<ScimUser> Users, List<ScimGroupResource>? Groups)> ReadAsync(CancellationToken cancellationToken)
    {
        if (!options.CanImport)
        {
            throw new InvalidOperationException("SCIM directory import is disabled.");
        }

        var token = string.IsNullOrEmpty(options.DirectoryToken)
            ? await oauth.GetDirectoryTokenAsync(options.DirectoryScope, cancellationToken).ConfigureAwait(false)
            : options.DirectoryToken;
        using var http = factory.CreateClient(nameof(ScimDirectory));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/scim+json"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        var users = await ReadPagesAsync<ScimUser>(http, "Users", "id,userName,active,externalId,roles", u => u.Id, cancellationToken).ConfigureAwait(false);
        if (users.Any(u => u.Roles?.Any(r => !ScimValue.IsValid(r?.Value)) == true))
        {
            throw new JsonException("Invalid directory role.");
        }

        if (!options.SyncGroups)
        {
            return (users, null);
        }

        var groups = await ReadPagesAsync<ScimGroupResource>(http, "Groups", "id,displayName,members", g => g.Id, cancellationToken).ConfigureAwait(false);
        foreach (var group in groups)
        {
            if (!ScimValue.IsValid(group.DisplayName) || group.Members?.Any(m => !ScimValue.IsUser(m)) == true)
            {
                throw new JsonException("Invalid group or unsupported nested group.");
            }
        }

        return (users, groups);
    }

    private async Task<List<T>> ReadPagesAsync<T>(HttpClient http, string resource, string attributes, Func<T, string?> getId, CancellationToken cancellationToken)
    {
        var records = new List<T>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int? total = null;
        do
        {
            var start = records.Count + 1;
            var address = string.Create(CultureInfo.InvariantCulture, $"{options.DirectoryUrl}/{resource}?startIndex={start}&count={options.PageSize}&attributes={attributes}");
            if (resource == "Users" && !string.IsNullOrWhiteSpace(options.Filter))
            {
                address += "&filter=" + Uri.EscapeDataString(options.Filter);
            }

            using var response = await http.GetAsync(new Uri(address), cancellationToken).ConfigureAwait(false);
            var content = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var page = JsonSerializer.Deserialize<Page<T>>(content, _json) ?? throw new JsonException();
            total ??= page.TotalResults;
            var items = page.Resources ?? [];
            if (total is null or < 0 or > MaxRecords || page.TotalResults != total
                || (page.StartIndex.HasValue && page.StartIndex != start)
                || (page.ItemsPerPage.HasValue && page.ItemsPerPage != items.Length)
                || (items.Length == 0 && total != 0) || records.Count + items.Length > total)
            {
                throw new JsonException("Invalid or inconsistent SCIM pagination.");
            }

            foreach (var item in items)
            {
                if (item is null || getId(item) is not { } id || !ScimValue.IsValid(id) || !ids.Add(id))
                {
                    throw new JsonException("Missing or repeated SCIM directory identifier.");
                }

                records.Add(item);
            }
        }
        while (records.Count < total);

        return records;
    }

    private sealed record Page<T>(int? TotalResults, int? StartIndex, int? ItemsPerPage, T[]? Resources);
}
